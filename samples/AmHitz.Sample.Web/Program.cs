using System.Globalization;
using System.Security.Claims;
using AmHitz.Sample.Web;
using AmHitz.Server;
using AmHitz.Server.PdfPig;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// The sample signs users in without a password. That is why it is reachable only from this computer.
var port = builder.Configuration.GetValue("Port", 5080);
builder.WebHost.ConfigureKestrel(server => server.ListenLocalhost(port));

var data = Directory.CreateDirectory(builder.Configuration["DataDirectory"] ?? Path.Combine(builder.Environment.ContentRootPath, "data"));
builder.Services.AddDbContext<SampleDb>(o => o.UseSqlite($"Data Source={Path.Combine(data.FullName, "sample.db")}"));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
builder.Services.AddAuthorization();
builder.Services
    .AddAmHitzServer<SampleDb>(o => o.StoragePath = Path.Combine(data.FullName, "print-jobs"))
    .AddHost<SampleHost>()
    .AddPdfPigInspection();

var app = builder.Build();
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<SampleDb>().Database.EnsureCreated();

app.UseRequestLocalization("en", "de");
app.UseDefaultFiles();
// After an update, a browser must not combine a former page with a new script.
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache" });
app.UseAuthentication();
app.UseAuthorization();

app.MapAmHitzDevices();
var user = app.MapAmHitzUsers();

// An endpoint of the application in the same group gets the same checks and error answers.
user.MapPost("/sample-document", async (PrintRequest request, HttpContext http, IAmHitzHost host, IPrintService print, CancellationToken ct) =>
{
    var employee = await host.GetUserAsync(http, ct) ?? throw new AmHitzException(AmHitz.ErrorCode.NotSignedIn);
    return await print.PrintAsync(employee, request,
        async (stream, c) => await stream.WriteAsync(SampleDocument.Create(employee.DisplayName, DateTime.Now), c), ct);
});

app.MapGet("/sample/employees", (SampleDb db, CancellationToken ct) => db.Employees.AsNoTracking().OrderBy(e => e.Id).ToListAsync(ct));
app.MapPost("/sample/sign-in/{id:int}", async (int id, HttpContext http, SampleDb db) =>
{
    if (await db.Employees.FindAsync(id) is not { IsActive: true } employee)
        return Results.NotFound();

    var identity = new ClaimsIdentity(
        [new(ClaimTypes.NameIdentifier, employee.Id.ToString(CultureInfo.InvariantCulture)), new(ClaimTypes.Name, employee.Name)],
        CookieAuthenticationDefaults.AuthenticationScheme);
    await http.SignInAsync(new ClaimsPrincipal(identity));
    return Results.NoContent();
});

app.Run();

