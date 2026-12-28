using System.Globalization;
using System.Net;
using AmHitz.Server;
using AmHitz.Server.Internal;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;

namespace AmHitz.Tests;

/// <summary>Settings and databases that need an application of their own.</summary>
public sealed class ServerSetupTests
{
    private static readonly PrinterShare Office = new("Office", PrinterSharing.Owner);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Devices_NeedHttpsEvenBehindAProxy()
    {
        using var app = new HttpsApp();
        var world = new TestWorld(app);
        var code = await world.PairingCodeAsync(await world.NewUserAsync());

        foreach (var statement in new[] { null, "http", "http, https" })
        {
            var plain = app.CreateClient();
            if (statement is not null)
                plain.DefaultRequestHeaders.Add("X-Forwarded-Proto", statement);
            await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.HttpsRequired, await new ReferenceClient(plain).TryPairAsync(code));
        }

        var http = app.CreateClient();
        http.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        await new ReferenceClient(http).PairAsync(code);
    }

    /// <summary>Without a setting the files lie outside of the application, separate for each installation and database.</summary>
    [Fact]
    public void Storage_WithoutSetting_LiesOutsideOfTheApplication()
    {
        using var app = new TestApp();
        var environment = app.Services.GetRequiredService<IHostEnvironment>();
        var store = new FileStore(Options.Create(new AmHitzServerOptions()), environment, app.Services.GetRequiredService<HostAccess>());
        Assert.DoesNotContain(environment.ContentRootPath, store.DirectoryPath);
        Assert.False(Directory.Exists(store.DirectoryPath));

        var one = FileStore.InstallationKey("/app", "Server=a;Database=b;Password=old");
        Assert.NotEqual(one, FileStore.InstallationKey("/app", "Server=a;Database=c;Password=old"));
        Assert.NotEqual(one, FileStore.InstallationKey("/other", "Server=a;Database=b;Password=old"));
        // A new password still means the same database.
        Assert.Equal(one, FileStore.InstallationKey("/app", "Server=a;Database=b;Password=new"));
    }

    /// <summary>A database that is not reachable at the start must not disable the storage until the next restart.</summary>
    [Fact]
    public void Storage_WorksAgainOnceTheDatabaseIsReachable()
    {
        using var app = new TestApp();
        var host = new UnreachableOnce(app.Services.GetRequiredService<HostAccess>(), app.Services.GetRequiredService<IServiceScopeFactory>());
        var store = new FileStore(Options.Create(new AmHitzServerOptions()), app.Services.GetRequiredService<IHostEnvironment>(), host);

        Assert.Throws<TimeoutException>(() => store.DirectoryPath);
        Assert.NotEmpty(store.DirectoryPath);
    }

    /// <summary>The second pairing runs completely between query and saving of the first one.</summary>
    [Fact]
    public async Task PairingTheSameInstallationTwiceAtOnce_KeepsOneDeviceAndTheLastToken()
    {
        using var app = new OverlapApp();
        var world = new TestWorld(app);
        var user = await world.NewUserAsync();
        var slow = new ReferenceClient(app.CreateClient());
        var fast = new ReferenceClient(app.CreateClient()) { InstallationId = slow.InstallationId };
        var code = await world.PairingCodeAsync(user);
        app.BeforeNewDevice = async () => await fast.PairAsync(await world.PairingCodeAsync(user));

        await slow.PairAsync(code);

        Assert.Null(app.BeforeNewDevice);
        Assert.Equal(fast.Id, slow.Id);
        Assert.Equal(1, await world.DbAsync(db => db.Devices.CountAsync(Ct)));
        await slow.PollAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await fast.TryPollAsync()).StatusCode);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void TestPage_ShowsTheSampleCompletelyInEveryFontSize(string language)
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        using var document = PdfDocument.Open(TestPage.Create("Office", "Test computer", DateTimeOffset.Now));
        var page = document.GetPage(1);
        Assert.Equal(5, page.Text.Count(c => c == '€'));
        // The vertical scale starts at 157 mm.
        Assert.All(page.Letters.Where(l => l.Value == "€"), l => Assert.True(l.BoundingBox.Right / 72 * 25.4 < 156));
    }

    [Fact]
    public async Task FullStorage_RefusesNewJobs()
    {
        using var app = new SmallStorageApp();
        var world = new TestWorld(app);
        var user = await world.NewUserAsync();
        var client = await world.PairedClientAsync(user, Office);
        Directory.CreateDirectory(app.StoragePath);
        File.WriteAllBytes(Path.Combine(app.StoragePath, $"{Guid.NewGuid():N}.pdf"), new byte[1024 * 1024]);

        await TestWorld.AssertRefusedAsync(HttpStatusCode.ServiceUnavailable, ErrorCode.StorageFull,
            await world.TryPrintAsync(user, client.Id, Office.Name));
    }

    [Fact]
    public Task GuidColumns_WorkOnSqlite() => PrintAndDeleteAsync(new GuidKeyApp());

    [Fact]
    public Task GuidColumns_WorkOnSqlServer()
    {
        Assert.SkipWhen(SqlServerApp.Server is null, $"{SqlServerApp.Variable} contains no connection string.");
        return PrintAndDeleteAsync(new SqlServerApp());
    }

    /// <summary>All queries once, on the database and with the column types of <paramref name="app"/>.</summary>
    private static async Task PrintAndDeleteAsync(TestApp app)
    {
        using var _ = app;
        var world = new TestWorld(app);
        var user = await world.NewUserAsync();
        var client = await world.PairedClientAsync(user, Office);
        var key = Guid.NewGuid();
        var jobs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => world.PrintAsync(user, client.Id, Office.Name, key)));
        Assert.Single(jobs.Select(j => j.Id).Distinct());
        var sha = Assert.Single(await client.PollAsync()).Sha256;
        await client.AcceptAsync(jobs[0].Id);
        var starts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.StartAsync(jobs[0].Id, Guid.NewGuid(), sha)));
        Assert.Single(starts, r => r.IsSuccessStatusCode);
        app.Time.Advance(TimeSpan.FromMinutes(6));
        await client.WorkAsync();
        await world.CleanUpAsync();
        Assert.Equal(JobFailureReason.OutcomeUnknown, (await world.RowAsync(jobs[0].Id)).Reason);

        var second = await world.PrintAsync(user, client.Id, Office.Name);
        await client.WorkAsync();
        Assert.Equal(JobStatus.HandedOver, (await world.JobAsync(user, second.Id)).Status);
        Assert.Equal(typeof(Guid), await world.DbAsync(db => Task.FromResult(
            db.Model.FindEntityType(typeof(PrintJob))!.FindProperty(nameof(PrintJob.UserId))!.GetTypeMapping().Converter!.ProviderClrType)));

        await world.PrintAsync(user, client.Id, Office.Name);
        await world.CleanUpAsync();
        await world.DbAsync(async db =>
        {
            await app.Services.GetRequiredService<IAmHitzMaintenance>().DeleteGroupAsync(db, world.GroupId, Ct);
            return 0;
        });
        await world.CleanUpAsync();
        Assert.False(await world.DbAsync(db => db.Jobs.AnyAsync(Ct)));
        Assert.Empty(world.Files());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.TryPollAsync()).StatusCode);
    }

    private sealed class HttpsApp : TestApp
    {
        protected override void Configure(AmHitzServerOptions options) => options.RequireHttps = null;
    }

    private sealed class UnreachableOnce(HostAccess inner, IServiceScopeFactory scopes) : HostAccess(scopes)
    {
        private bool _failed;

        public override Task<ContextLease> OpenAsync(CancellationToken ct)
        {
            if (_failed)
                return inner.OpenAsync(ct);
            _failed = true;
            throw new TimeoutException();
        }
    }

    private sealed class OverlapApp : TestApp
    {
        /// <summary>Runs once, before the next new device is saved.</summary>
        public Func<Task>? BeforeNewDevice { get; set; }

        protected override void AddDatabase(IServiceCollection services) => services.AddDbContext<TestDb>(o => o
            .UseSqlite($"Data Source={Path.Combine(Folder, "test.db")}").AddInterceptors(new Interceptor(this)));

        private sealed class Interceptor(OverlapApp app) : SaveChangesInterceptor
        {
            public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
            {
                if (app.BeforeNewDevice is { } action && data.Context!.ChangeTracker.Entries<PrintDevice>().Any(e => e.State == EntityState.Added))
                {
                    app.BeforeNewDevice = null;
                    await action();
                }

                return result;
            }
        }
    }

    private sealed class SmallStorageApp : TestApp
    {
        protected override void Configure(AmHitzServerOptions options) => options.MaxStorageMegabytes = 1;
    }

    private class GuidKeyDb(DbContextOptions<GuidKeyDb> options) : TestDb(options)
    {
        protected override void Configure(AmHitzModelOptions options)
        {
            options.UserIdConversion = options.GroupIdConversion = AmHitzKeys.Guid;
            (options.DevicesTable, options.JobsTable) = ("Devices", "Jobs");
        }
    }

    /// <summary>The context comes from a factory, as in applications with long-lived pages.</summary>
    private class GuidKeyApp : TestApp
    {
        protected override void AddDatabase(IServiceCollection services)
        {
            services.AddDbContextFactory<GuidKeyDb>(UseDatabase);
            services.AddScoped<TestDb>(s => s.GetRequiredService<IDbContextFactory<GuidKeyDb>>().CreateDbContext());
        }

        protected override AmHitzServerBuilder AddServer(IServiceCollection services) => services.AddAmHitzServer<GuidKeyDb>(SetOptions);

        protected virtual void UseDatabase(DbContextOptionsBuilder options)
            => options.UseSqlite($"Data Source={Path.Combine(Folder, "guid.db")}");
    }

    private sealed class SqlServerApp : GuidKeyApp
    {
        public const string Variable = "AMHITZ_TEST_SQLSERVER";
        private readonly string _database = $"AmHitz_Test_{Guid.NewGuid():N}";

        public static string? Server => Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } value ? value : null;

        protected override void UseDatabase(DbContextOptionsBuilder options)
            => options.UseSqlServer(new SqlConnectionStringBuilder(Server) { InitialCatalog = _database }.ConnectionString);

        protected override void CloseDatabase()
        {
            using var scope = Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<TestDb>().Database.EnsureDeleted();
        }
    }
}
