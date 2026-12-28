# Add printing to your application

This guide adds the server part to an existing ASP.NET Core application with Entity Framework Core and a sign-in. The [sample application](../../samples/AmHitz.Sample.Web/README.md) shows the finished result with a page.

The examples use SQLite, a table `Employees` with numeric ids and the department as the group. Replace them with what your application has.

## 1. Packages

```powershell
dotnet add package AmHitz.Server --prerelease
dotnet add package AmHitz.Server.PdfPig --prerelease
```

- AmHitz needs .NET 10 with EF Core 10, or .NET 11 with EF Core 11. The database provider comes from your application, for example `Microsoft.EntityFrameworkCore.Sqlite` or `Microsoft.EntityFrameworkCore.SqlServer`, in the same major version.
- All `AmHitz` packages in a program must have the same version. Update them together; NuGet reports an error otherwise.
- `AmHitz.Server.PdfPig` checks PDF files that users upload. Without it, uploads are refused; everything else works.

## 2. Tables

AmHitz stores devices and jobs in the `DbContext` of your application.

```csharp
// AppDb.cs
using AmHitz.Server;
using Microsoft.EntityFrameworkCore;

public class Employee
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public required string Department { get; set; }
    public bool IsActive { get; set; } = true;
}

public class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<Employee> Employees => Set<Employee>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddAmHitz();
}
```

The packages contain no migrations. Create one as for any other change of your model, now and after an update of AmHitz that changes the tables:

```powershell
dotnet add package Microsoft.EntityFrameworkCore.Design
dotnet ef migrations add AddPrinting
dotnet ef database update
```

`dotnet ef` is a tool of its own: `dotnet tool install --global dotnet-ef`. `EnsureCreated` is only an option for a new, empty database: it does not add tables to an existing one.

User and group ids are text of up to 128 characters. For other column types and table names, see the [public API](../reference/public-api.md#setup-in-the-host-application).

## 3. Users

AmHitz has no sign-in of its own. It asks your application who is behind a request and who is still active.

```csharp
// AppPrintHost.cs
using System.Globalization;
using System.Security.Claims;
using AmHitz.Server;
using Microsoft.EntityFrameworkCore;

public class AppPrintHost(AppDb db) : IAmHitzHost
{
    public async ValueTask<AmHitzUser?> GetUserAsync(HttpContext context, CancellationToken ct)
    {
        // null: nobody is signed in, or the user no longer exists. AmHitz then answers 401.
        if (!int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            || await db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id && e.IsActive, ct) is not { } employee)
        {
            return null;
        }

        return new AmHitzUser(GetIdentity(employee), employee.Name, employee.Department);
    }

    public async ValueTask<IReadOnlySet<AmHitzIdentity>> GetActiveAsync(
        IReadOnlyCollection<AmHitzIdentity> identities, CancellationToken ct)
    {
        var ids = identities.Select(i => int.Parse(i.UserId, CultureInfo.InvariantCulture)).ToList();
        var active = await db.Employees.AsNoTracking().Where(e => ids.Contains(e.Id) && e.IsActive).ToListAsync(ct);
        return active.Select(GetIdentity).Intersect(identities).ToHashSet();
    }

    private static AmHitzIdentity GetIdentity(Employee employee)
        => new(employee.Id.ToString(CultureInfo.InvariantCulture), employee.Department);
}
```

- **The protection of the user endpoints depends on `GetUserAsync`.** Return `null` for everyone who is not signed in, never a default user.
- `GetActiveAsync` decides on every call of a print client whether its user may still print. Return the ids exactly as they were passed. With `Guid` keys, that means the format of `Guid.ToString()`: lower case with hyphens.
- Users share printers only within their group. An application without groups returns the same `GroupId` for everyone.

## 4. Services and endpoints

```csharp
// Program.cs
using AmHitz.Server;
using AmHitz.Server.PdfPig;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<AppDb>(o => o.UseSqlite(builder.Configuration.GetConnectionString("Default")));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
builder.Services.AddAuthorization();

builder.Services
    .AddAmHitzServer<AppDb>(o => builder.Configuration.Bind("AmHitz", o))
    .AddHost<AppPrintHost>()
    .AddPdfPigInspection();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

app.MapAmHitzDevices();   // for print clients, which bring their own token
app.MapAmHitzUsers();     // for the page of the signed-in user
app.Run();
```

`AddDbContextFactory` works as well as `AddDbContext`. The sign-in itself, here with a cookie, is that of your application.

Your page calls the [user endpoints](../reference/print-contract.md#user-endpoints). Changing calls need the header `X-AmHitz-Request: 1`:

```js
const code = await fetch('/amhitz/print/pairing-codes', { method: 'POST', headers: { 'X-AmHitz-Request': '1' } });
```

To print documents of your application, call [`IPrintService.PrintAsync`](../reference/public-api.md#printing-from-the-application) in an endpoint or page of your own.

## 5. Storage

Between the order and the handover, the PDF files are on the disk of the server. Set the folder explicitly in production:

```json
{
  "AmHitz": { "StoragePath": "/var/lib/my-app/print-jobs" }
}
```

- The folder must belong to this application alone, must be writable and must not be served to browsers. AmHitz deletes files in it that no job needs any more.
- Without a setting, AmHitz uses a folder of the user running the server, below its local application data. In a container that folder is lost with the container, and with it the files of waiting jobs.
- Run only one instance of the server. Pairing codes and the activity of the devices are in its memory.

## 6. HTTPS and reverse proxies

Outside of the development environment, print clients need HTTPS. If a reverse proxy accepts the HTTPS connection and passes the calls on over HTTP, two settings are necessary.

**In the proxy:** replace the headers instead of extending what the caller sent. For nginx:

```nginx
proxy_set_header Host $host;
proxy_set_header X-Forwarded-For $remote_addr;
proxy_set_header X-Forwarded-Proto $scheme;
```

**In the application:** name the proxy, before all other middleware.

```csharp
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    KnownProxies = { IPAddress.Parse("10.0.0.5") },
});
```

- Without this, AmHitz sees the address of the proxy instead of that of the caller. The limit for wrong pairing codes then applies to all users together: ten wrong codes in a minute block pairing for everyone.
- AmHitz never reads `X-Forwarded-Proto` itself, because anyone can send it. Without this setting, or if the address of the proxy is missing in it, a print client behind the proxy is refused with `httpsRequired`.
- **A proxy on the same computer must send these headers.** Many proxies, nginx among them, send none by default. AmHitz then takes the calls for direct ones from this computer and accepts them, even if the caller reached the proxy without HTTPS. Let the proxy redirect HTTP to HTTPS in any case.
- Direct connections from the same computer may use HTTP. A connection with headers of a proxy does not count as direct.

## 7. Language of the messages

The user endpoints send a `message` in the language of `CurrentUICulture`. For English and German according to the browser, add this before the endpoints:

```csharp
app.UseRequestLocalization("en", "de");
```

Without it, all users get the language of the server.

## 8. Check it

1. Call `/amhitz/print/targets` without being signed in: the answer must be 401.
2. Sign in and create a pairing code.
3. Start a print client, enter the address of the server and the code, and share a printer.
4. Print the test page with `POST /amhitz/print/jobs/test-page`, or use the page of the sample application as a template.
