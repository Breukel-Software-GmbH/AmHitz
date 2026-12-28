# Add printing to your application

This guide adds the server part to an existing ASP.NET Core application with Entity Framework Core and a sign-in. The [sample application](../../samples/AmHitz.Sample.Web/README.md) shows the finished result with a page.

The examples use SQLite, a table `Employees` with numeric ids and the department as the group. Replace them with what your application has.

## 1. Packages

```powershell
dotnet add package AmHitz.Server --prerelease
dotnet add package AmHitz.Server.PdfPig --prerelease
dotnet add package Microsoft.EntityFrameworkCore.Sqlite
dotnet add package Microsoft.EntityFrameworkCore.Design
```

- AmHitz needs .NET 10 with EF Core 10, or .NET 11 with EF Core 11. The database provider comes from your application, for example `Microsoft.EntityFrameworkCore.Sqlite` or `Microsoft.EntityFrameworkCore.SqlServer`, in the same major version. With .NET 10, add `--version 10.*` to the two commands for EF Core.
- All `AmHitz` packages in a program must have the same version, so update them together. If only `AmHitz.Server` is updated, NuGet gives no more than the warning NU1608, and the program may fail while it runs. Turn the warning into an error in your project file:

  ```xml
  <PropertyGroup>
    <WarningsAsErrors>$(WarningsAsErrors);NU1608</WarningsAsErrors>
  </PropertyGroup>
  ```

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

The packages contain no migrations. You create one in [step 4](#create-the-tables), once the `DbContext` is registered.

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

`AddDbContextFactory` works as well as `AddDbContext`. The connection string is in `appsettings.json`:

```json
{
  "ConnectionStrings": { "Default": "Data Source=app.db" }
}
```

### Create the tables

Create a migration as for any other change of your model, now and after an update of AmHitz that changes the tables:

```powershell
dotnet ef migrations add AddPrinting
dotnet ef database update
```

`dotnet ef` is a tool of its own: `dotnet tool install --global dotnet-ef`. `EnsureCreated` is only an option for a new, empty database: it does not add tables to an existing one.

### Sign-in

The sign-in itself, here with a cookie, is that of your application. It has to set the claim that `AppPrintHost` reads, here `ClaimTypes.NameIdentifier` with the id of the employee. If your application has no sign-in yet, this one is enough to try AmHitz. It asks for no password, so it must never leave the development environment. Add it before `app.Run()`:

```csharp
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;

if (app.Environment.IsDevelopment())
{
    app.MapPost("/dev/sign-in", async (HttpContext http, AppDb db) =>
    {
        var employee = await db.Employees.FirstOrDefaultAsync();
        if (employee is null)
        {
            db.Employees.Add(employee = new Employee { Name = "Alex", Department = "Office" });
            await db.SaveChangesAsync();
        }

        await http.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, employee.Id.ToString())], CookieAuthenticationDefaults.AuthenticationScheme)));
    });
}
```

### Calls of the page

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
client_max_body_size 26m;
```

The last line is for uploads: nginx refuses more than 1 MB by default, AmHitz accepts files of up to 25 MB.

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
3. Start a [print client](#a-print-client), enter the address of the server and the code, and share a printer.
4. Print the test page with `POST /amhitz/print/jobs/test-page`, or use the page of the sample application as a template.

### A print client

The program on the computer with the printer is a small project of your own. It needs the .NET 11 SDK, or .NET 10 with `net10.0` in the project file. For Windows:

```powershell
dotnet new console --name PrintClient --framework net11.0
cd PrintClient
```

Change the target framework in `PrintClient.csproj` to `net11.0-windows10.0.19041.0`, then add the packages:

```powershell
dotnet add package AmHitz.Client.Windows --prerelease
dotnet add package AmHitz.Client.Terminal --prerelease
```

```csharp
// Program.cs
using AmHitz.Client;
using AmHitz.Client.Terminal;
using AmHitz.Client.Windows;

var options = new ClientOptions { AppId = "com.example.app", AppName = "Example" };
return await TerminalClient.RunAsync(args, options, new WindowsPrintOutput(), new DpapiTokenProtector());
```

`dotnet run` starts it. On a Mac, keep `net11.0` and use `AmHitz.Client.Mac` with `MacPrintOutput` and `KeychainTokenProtector(options.AppId)`. For a window with your web application and printing in one program, see the [shell](../reference/public-api.md#shell).
