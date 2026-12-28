using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using AmHitz.Server;
using AmHitz.Server.Internal;
using AmHitz.Server.PdfPig;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmHitz.Tests;

public class TestUser
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string GroupId { get; set; } = string.Empty;

    public string Name { get; set; } = "Test User";

    public bool IsActive { get; set; } = true;

    public AmHitzIdentity Identity => new(Id, GroupId);
}

public class TestDb(DbContextOptions options) : DbContext(options)
{
    public DbSet<TestUser> Users => Set<TestUser>();

    public DbSet<PrintDevice> Devices => Set<PrintDevice>();

    public DbSet<PrintJob> Jobs => Set<PrintJob>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddAmHitz(Configure);
        modelBuilder.Entity<TestUser>().Ignore(u => u.Identity);
    }

    protected virtual void Configure(AmHitzModelOptions options)
    {
    }
}

public class TestHost(TestDb db) : IAmHitzHost
{
    public const string UserHeader = "X-Test-User";

    public async ValueTask<AmHitzUser?> GetUserAsync(HttpContext context, CancellationToken ct)
    {
        var id = context.Request.Headers[UserHeader].ToString();
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id && u.IsActive, ct) is { } user
            ? new AmHitzUser(user.Identity, user.Name, "Test Group")
            : null;
    }

    public async ValueTask<IReadOnlySet<AmHitzIdentity>> GetActiveAsync(IReadOnlyCollection<AmHitzIdentity> identities, CancellationToken ct)
        => (await db.Users.AsNoTracking().Where(u => u.IsActive).ToListAsync(ct)).Select(u => u.Identity).Intersect(identities).ToHashSet();
}

/// <summary>Gate that a test can close.</summary>
public sealed class TestGate(TestGate.State state) : IAmHitzWriteGate
{
    public async ValueTask<string?> CheckAsync(AmHitzOperation operation, CancellationToken ct)
    {
        await state.Asked(operation);
        return state.Refused(operation) ? "standby" : null;
    }

    public sealed class State
    {
        public Predicate<AmHitzOperation> Refused { get; set; } = _ => false;

        /// <summary>Lets a test hold up an operation.</summary>
        public Func<AmHitzOperation, Task> Asked { get; set; } = _ => Task.CompletedTask;
    }
}

public sealed class AdjustableTime : TimeProvider
{
    private TimeSpan _offset;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

    public void Advance(TimeSpan duration) => _offset += duration;
}

/// <summary>
/// Web application with AmHitz, adjustable clock, own database and recorded log. The cleanup does not run in the
/// background, the tests call it.
/// </summary>
public class TestApp : IDisposable
{
    public const string DocumentPath = PrintContract.UserPath + "/jobs/document";
    private readonly WebApplication _app;

    public TestApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(new Recorder(Log)).SetMinimumLevel(LogLevel.Trace);
        builder.Services.AddSingleton<TimeProvider>(Time);
        builder.Services.AddSingleton(Gate);
        AddDatabase(builder.Services);
        AddInspection(AddServer(builder.Services).AddHost<TestHost>().AddWriteGate<TestGate>());
        foreach (var service in builder.Services.Where(s => s.ServiceType == typeof(IHostedService)
                     && s.ImplementationType == typeof(CleanupService)).ToList())
        {
            builder.Services.Remove(service);
        }

        _app = builder.Build();
        AddMiddleware(_app);
        _app.MapAmHitzDevices();
        _app.MapAmHitzUsers().MapPost("/jobs/document", async (PrintRequest request, HttpContext http, IAmHitzHost host, IPrintService print) =>
            Results.Json(await print.PrintAsync((await host.GetUserAsync(http, http.RequestAborted))!, request,
                (stream, ct) => stream.WriteAsync(Document, ct).AsTask(), http.RequestAborted), PrintContract.Json));
        using (var scope = _app.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<TestDb>().Database.EnsureCreated();
        _app.Start();
    }

    public static byte[] Document { get; } = TestPdf.WithPages(2);

    public string Folder { get; } = Directory.CreateTempSubdirectory("amhitz-test-").FullName;

    public string StoragePath => Path.Combine(Folder, "files");

    public AdjustableTime Time { get; } = new();

    public TestGate.State Gate { get; } = new();

    public ConcurrentQueue<string> Log { get; } = new();

    public IServiceProvider Services => _app.Services;

    public HttpMessageHandler CreateHandler() => _app.GetTestServer().CreateHandler();

    public HttpClient CreateClient() => _app.GetTestClient();

    public void Dispose()
    {
        _app.StopAsync().GetAwaiter().GetResult();
        CloseDatabase();
        ((IDisposable)_app).Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(Folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Configure(AmHitzServerOptions options)
    {
    }

    protected virtual void AddMiddleware(IApplicationBuilder app)
    {
    }

    protected virtual void AddDatabase(IServiceCollection services)
        => services.AddDbContext<TestDb>(o => o.UseSqlite($"Data Source={Path.Combine(Folder, "test.db")}"));

    protected virtual void CloseDatabase()
    {
    }

    protected virtual AmHitzServerBuilder AddServer(IServiceCollection services) => services.AddAmHitzServer<TestDb>(SetOptions);

    protected virtual void AddInspection(AmHitzServerBuilder builder) => builder.AddPdfPigInspection();

    protected void SetOptions(AmHitzServerOptions options)
    {
        options.StoragePath = StoragePath;
        options.RequireHttps = false;
        Configure(options);
    }

    private sealed class Recorder(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => lines.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}

/// <summary>Users, devices and calls around printing.</summary>
public sealed class TestWorld(TestApp app)
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public TestApp App { get; } = app;

    public string GroupId { get; } = Guid.NewGuid().ToString();

    public async Task<T> DbAsync<T>(Func<TestDb, Task<T>> query)
    {
        await using var scope = App.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<TestDb>());
    }

    public async Task<TestUser> NewUserAsync(string? groupId = null)
    {
        var user = new TestUser { GroupId = groupId ?? GroupId };
        await DbAsync(db =>
        {
            db.Users.Add(user);
            return db.SaveChangesAsync(Ct);
        });
        return user;
    }

    public Task DeactivateAsync(TestUser user)
        => DbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false), Ct));

    /// <summary>The page of a user.</summary>
    public HttpClient Web(TestUser user)
    {
        var client = App.CreateClient();
        client.DefaultRequestHeaders.Add(TestHost.UserHeader, user.Id);
        client.DefaultRequestHeaders.Add(PrintContract.RequestHeader, "1");
        return client;
    }

    public async Task<string> PairingCodeAsync(TestUser user)
    {
        using var web = Web(user);
        return (await ReadAsync<PairingCode>(await web.PostAsync($"{PrintContract.UserPath}/pairing-codes", null, Ct))).Code;
    }

    /// <summary>Pairs through code and contract, reports the printers and polls once.</summary>
    public async Task<ReferenceClient> PairedClientAsync(TestUser user, params PrinterShare[] printers)
    {
        var client = new ReferenceClient(App.CreateClient());
        await client.PairAsync(await PairingCodeAsync(user));
        await client.SetPrintersAsync(printers);
        await client.PollAsync();
        return client;
    }

    public async Task<List<PrintTarget>> TargetsAsync(TestUser user)
    {
        using var web = Web(user);
        return await ReadAsync<List<PrintTarget>>(await web.GetAsync($"{PrintContract.UserPath}/targets", Ct));
    }

    public async Task<HttpResponseMessage> TryPrintAsync(TestUser user, Guid deviceId, string printer, Guid? key = null, string title = "Document")
    {
        using var web = Web(user);
        return await web.PostAsJsonAsync(TestApp.DocumentPath, new PrintRequest(deviceId, printer, key ?? Guid.NewGuid(), title), Ct);
    }

    public async Task<PrintJobInfo> PrintAsync(TestUser user, Guid deviceId, string printer, Guid? key = null, string title = "Document")
        => await ReadAsync<PrintJobInfo>(await TryPrintAsync(user, deviceId, printer, key, title));

    public async Task<HttpResponseMessage> TryPrintTestPageAsync(TestUser user, Guid deviceId, string printer)
    {
        using var web = Web(user);
        return await web.PostAsJsonAsync($"{PrintContract.UserPath}/jobs/test-page",
            new TestPageRequest(deviceId, printer, Guid.NewGuid()), Ct);
    }

    public async Task<PrintJobInfo> JobAsync(TestUser user, Guid jobId)
    {
        using var web = Web(user);
        return (await ReadAsync<List<PrintJobInfo>>(await web.GetAsync($"{PrintContract.UserPath}/jobs", Ct))).Single(j => j.Id == jobId);
    }

    public Task<PrintJob> RowAsync(Guid jobId) => DbAsync(db => db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, Ct));

    public string[] Files() => Directory.Exists(App.StoragePath) ? Directory.GetFiles(App.StoragePath) : [];

    public bool HasFile(string name) => File.Exists(Path.Combine(App.StoragePath, name));

    public async Task CleanUpAsync()
    {
        using var service = ActivatorUtilities.CreateInstance<CleanupService>(App.Services);
        await service.CleanUpAsync(Ct);
    }

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<T>(PrintContract.Json, Ct))!;
    }

    public static async Task AssertRefusedAsync(HttpStatusCode status, ErrorCode code, HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(status == response.StatusCode, $"{(int)response.StatusCode} {text}");
        Assert.Contains($"\"code\":\"{System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(code.ToString())}\"", text);
    }
}
