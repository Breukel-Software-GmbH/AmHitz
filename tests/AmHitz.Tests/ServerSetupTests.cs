using System.Globalization;
using System.Net;
using AmHitz.Server;
using AmHitz.Server.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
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

    /// <summary>The host trusts the proxy 10.0.0.5 and, by default of ASP.NET Core, the same computer.</summary>
    [Theory]
    [InlineData(true, "192.0.2.7", null, null, false)]
    [InlineData(true, "192.0.2.7", null, "https", false)]
    [InlineData(true, "192.0.2.7", "127.0.0.1", "https", false)]
    [InlineData(true, "10.0.0.5", "192.0.2.7", "https", true)]
    [InlineData(true, "10.0.0.5", "192.0.2.7", "http", false)]
    [InlineData(true, "10.0.0.5", "192.0.2.7", "https, http", false)]
    [InlineData(true, "127.0.0.1", "192.0.2.7", "https", true)]
    [InlineData(true, "127.0.0.1", "192.0.2.7", "http", false)]
    [InlineData(true, "127.0.0.1", null, "http", false)]
    [InlineData(true, "127.0.0.1", null, null, true)]
    [InlineData(false, "10.0.0.5", "192.0.2.7", "https", false)]
    [InlineData(false, "127.0.0.1", "192.0.2.7", "https", false)]
    [InlineData(false, "127.0.0.1", "192.0.2.7", null, false)]
    [InlineData(false, "127.0.0.1", null, null, true)]
    [InlineData(false, "::1", null, null, true)]
    public async Task Devices_NeedHttpsOrADirectConnectionFromTheSameComputer(
        bool trustsProxies, string address, string? forwardedFor, string? forwardedProto, bool allowed)
    {
        using var app = new HttpsApp(trustsProxies);
        var world = new TestWorld(app);
        var code = await world.PairingCodeAsync(await world.NewUserAsync());
        var http = app.CreateClient();
        http.DefaultRequestHeaders.Add(HttpsApp.AddressHeader, address);
        if (forwardedFor is not null)
            http.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        if (forwardedProto is not null)
            http.DefaultRequestHeaders.Add("X-Forwarded-Proto", forwardedProto);
        var client = new ReferenceClient(http);

        if (allowed)
            await client.PairAsync(code);
        else
            await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.HttpsRequired, await client.TryPairAsync(code));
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
        app.Before[EntityState.Added] = async () => await fast.PairAsync(await world.PairingCodeAsync(user));

        await slow.PairAsync(code);

        Assert.Empty(app.Before);
        Assert.Equal(fast.Id, slow.Id);
        Assert.Equal(1, await world.DbAsync(db => db.Devices.CountAsync(Ct)));
        await slow.PollAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await fast.TryPollAsync()).StatusCode);
    }

    /// <summary>A new pairing ends the former one, whatever the former client is doing with its tokens at that moment.</summary>
    [Fact]
    public async Task PairingWhileTheNewTokenIsUsedForTheFirstTime_EndsTheFormerPairing()
    {
        using var app = new OverlapApp();
        var (former, fresh, code) = await RepairAsync(app);
        var renewed = await RenewAsync(former);
        app.Before[EntityState.Modified] = async () => await fresh.PairAsync(code);

        former.Token = renewed;
        Assert.Equal(HttpStatusCode.Unauthorized, (await former.TryPollAsync()).StatusCode);

        Assert.Empty(app.Before);
        await fresh.PollAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await former.TryPollAsync()).StatusCode);
    }

    [Fact]
    public async Task PairingWhileTheTokenIsRenewed_GivesTheFormerPairingNoSuccessor()
    {
        using var app = new OverlapApp();
        var (former, fresh, code) = await RepairAsync(app);
        app.Before[EntityState.Modified] = async () => await fresh.PairAsync(code);

        Assert.Equal(HttpStatusCode.Unauthorized, (await former.SendAsync(HttpMethod.Post, "token")).StatusCode);

        Assert.Empty(app.Before);
        await fresh.PollAsync();
        Assert.Null(await new TestWorld(app).DbAsync(db => db.Devices.Select(d => d.NextTokenHash).SingleAsync(Ct)));
    }

    [Fact]
    public async Task TokenRenewedWhilePairing_DoesNotSurviveIt()
    {
        using var app = new OverlapApp();
        var (former, fresh, code) = await RepairAsync(app);
        var renewed = string.Empty;
        app.Before[EntityState.Modified] = async () => renewed = await RenewAsync(former);

        await fresh.PairAsync(code);

        Assert.Empty(app.Before);
        former.Token = renewed;
        Assert.Equal(HttpStatusCode.Unauthorized, (await former.TryPollAsync()).StatusCode);
        await fresh.PollAsync();
    }

    private static async Task<(ReferenceClient Former, ReferenceClient Fresh, string Code)> RepairAsync(TestApp app)
    {
        var world = new TestWorld(app);
        var user = await world.NewUserAsync();
        var former = await world.PairedClientAsync(user, Office);
        return (former, new ReferenceClient(app.CreateClient()) { InstallationId = former.InstallationId }, await world.PairingCodeAsync(user));
    }

    private static async Task<string> RenewAsync(ReferenceClient client)
        => (await TestWorld.ReadAsync<DeviceTokenResponse>(await client.SendAsync(HttpMethod.Post, "token"))).Token;

    [Fact]
    public async Task SimultaneousPairingAttempts_CannotPassTheLimitTogether()
    {
        const int Attempts = 15;
        using var app = new TestApp();
        var limit = new AmHitzServerOptions().MaxPairingAttemptsPerMinute;
        var client = new ReferenceClient(app.CreateClient());

        // Attempts that fail for another reason do not count.
        app.Gate.Refused = o => o == AmHitzOperation.Pair;
        for (var i = 0; i <= limit; i++)
            Assert.Equal(HttpStatusCode.Locked, (await client.TryPairAsync("WRONG")).StatusCode);
        app.Gate.Refused = _ => false;

        var waiting = 0;
        var go = new TaskCompletionSource();
        app.Gate.Asked = operation =>
        {
            if (operation != AmHitzOperation.Pair)
                return Task.CompletedTask;
            Interlocked.Increment(ref waiting);
            return go.Task;
        };
        var attempts = Enumerable.Range(0, Attempts).Select(_ => client.TryPairAsync("WRONG")).ToList();
        await TestComputer.WaitAsync(() => Volatile.Read(ref waiting) + attempts.Count(a => a.IsCompleted) == Attempts);
        go.SetResult();

        var codes = (await Task.WhenAll(attempts)).Select(r => r.StatusCode).ToList();
        Assert.Equal(limit, codes.Count(c => c == HttpStatusCode.Forbidden));
        Assert.Equal(Attempts - limit, codes.Count(c => c == HttpStatusCode.TooManyRequests));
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
    public async Task Storage_IsNotExceededByFilesThatAreBeingWritten()
    {
        const int Large = 600 * 1024;
        using var app = new SmallStorageApp();
        var world = new TestWorld(app);
        var user = await world.NewUserAsync();
        var client = await world.PairedClientAsync(user, Office);
        var written = new TaskCompletionSource();
        var go = new TaskCompletionSource();

        var first = PrintAsync(app, user, client.Id, async stream =>
        {
            await stream.WriteAsync(Pdf(Large), Ct);
            written.SetResult();
            await go.Task;
        });
        await written.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var error = await Assert.ThrowsAsync<AmHitzException>(
            () => PrintAsync(app, user, client.Id, stream => stream.WriteAsync(Pdf(Large), Ct).AsTask()));
        Assert.Equal(ErrorCode.StorageFull, error.Code);
        // What the refused one had set aside is free again.
        await PrintAsync(app, user, client.Id, stream => stream.WriteAsync(Pdf(100 * 1024), Ct).AsTask());

        go.SetResult();
        await first;
        // A single file does not fit into the rest either.
        error = await Assert.ThrowsAsync<AmHitzException>(
            () => PrintAsync(app, user, client.Id, stream => stream.WriteAsync(Pdf(Large), Ct).AsTask()));
        Assert.Equal(ErrorCode.StorageFull, error.Code);
        Assert.Equal(700 * 1024, world.Files().Sum(f => new FileInfo(f).Length));

        static byte[] Pdf(int size)
        {
            var file = new byte[size];
            "%PDF-"u8.CopyTo(file);
            return file;
        }
    }

    [Fact]
    public async Task LastPlaceForAJob_IsGivenOnlyOnce()
    {
        using var app = new FewJobsApp();
        var world = new TestWorld(app);
        var user = await world.NewUserAsync();
        var client = await world.PairedClientAsync(user, Office);
        await world.PrintAsync(user, client.Id, Office.Name);
        var started = new TaskCompletionSource();
        var go = new TaskCompletionSource();

        var slow = PrintAsync(app, user, client.Id, async _ =>
        {
            started.SetResult();
            await go.Task;
            throw new InvalidOperationException("report failed");
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await TestWorld.AssertRefusedAsync(HttpStatusCode.TooManyRequests, ErrorCode.TooManyWaitingJobs,
            await world.TryPrintAsync(user, client.Id, Office.Name));

        // A failed job gives its place back.
        go.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => slow);
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => world.TryPrintAsync(user, client.Id, Office.Name)));
        Assert.Single(responses, r => r.IsSuccessStatusCode);
        Assert.Equal(2, (await client.PollAsync()).Count);
    }

    private static Task<PrintJobInfo> PrintAsync(TestApp app, TestUser user, Guid deviceId, Func<Stream, Task> write)
        => app.Services.GetRequiredService<IPrintService>().PrintAsync(new AmHitzUser(user.Identity, user.Name, ""),
            new PrintRequest(deviceId, Office.Name, Guid.NewGuid(), "x"), (stream, _) => write(stream), Ct);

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

    private sealed class HttpsApp(bool trustsProxies) : TestApp
    {
        public const string AddressHeader = "X-Test-Address";

        protected override void Configure(AmHitzServerOptions options) => options.RequireHttps = null;

        protected override void AddMiddleware(IApplicationBuilder app)
        {
            app.Use((http, next) =>
            {
                if (IPAddress.TryParse(http.Request.Headers[AddressHeader], out var address))
                    http.Connection.RemoteIpAddress = address;
                return next(http);
            });
            if (!trustsProxies)
                return;

            app.UseForwardedHeaders(new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                KnownProxies = { IPAddress.Parse("10.0.0.5") },
            });
        }
    }

    private sealed class FewJobsApp : TestApp
    {
        protected override void Configure(AmHitzServerOptions options) => options.MaxOpenJobsPerDevice = 2;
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
        /// <summary>Runs once, before the next new or changed device is saved.</summary>
        public Dictionary<EntityState, Func<Task>> Before { get; } = [];

        protected override void AddDatabase(IServiceCollection services) => services.AddDbContext<TestDb>(o => o
            .UseSqlite($"Data Source={Path.Combine(Folder, "test.db")}").AddInterceptors(new Interceptor(this)));

        private sealed class Interceptor(OverlapApp app) : SaveChangesInterceptor
        {
            public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
            {
                if (data.Context!.ChangeTracker.Entries<PrintDevice>().FirstOrDefault() is { } device && app.Before.Remove(device.State, out var action))
                    await action();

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
