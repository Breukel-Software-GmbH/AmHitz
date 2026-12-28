using System.Net;
using System.Net.Http.Json;
using AmHitz.Server;
using AmHitz.Server.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;

namespace AmHitz.Tests;

/// <summary>Print contract of the server, through HTTP with the <see cref="ReferenceClient"/>.</summary>
public sealed class ServerTests : IClassFixture<TestApp>
{
    private static readonly PrinterShare Office = new("Büro", PrinterSharing.Owner);
    private static readonly PrinterShare Hall = new("Hall", PrinterSharing.Group);
    private static readonly PrinterShare Storage = new("Storage", PrinterSharing.None);

    private readonly TestApp _app;
    private readonly TestWorld _world;

    public ServerTests(TestApp app)
    {
        _app = app;
        _world = new TestWorld(app);
        // Counters and activity from the previous test expire with it.
        app.Time.Advance(TimeSpan.FromMinutes(3));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------- Pairing and token ----------

    [Fact]
    public async Task PairingCode_WorksOnceAndOnlyForTenMinutes()
    {
        var user = await _world.NewUserAsync();
        var code = await _world.PairingCodeAsync(user);
        var client = new ReferenceClient(_app.CreateClient());

        var pairing = await client.PairAsync(code.ToLowerInvariant().Replace("-", " "));
        Assert.Equal(("Test User", "Test Group"), (pairing.UserName, pairing.GroupName));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PairingCodeInvalid, await client.TryPairAsync(code));

        var later = await _world.PairingCodeAsync(user);
        _app.Time.Advance(TimeSpan.FromMinutes(11));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PairingCodeInvalid, await client.TryPairAsync(later));
    }

    [Fact]
    public async Task NewPairingCode_ReplacesTheFormerOne()
    {
        var user = await _world.NewUserAsync();
        var first = await _world.PairingCodeAsync(user);
        var second = await _world.PairingCodeAsync(user);
        var client = new ReferenceClient(_app.CreateClient());

        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PairingCodeInvalid, await client.TryPairAsync(first));
        await client.PairAsync(second);
    }

    [Fact]
    public async Task GuessingPairingCodes_IsSlowedDown()
    {
        var client = new ReferenceClient(_app.CreateClient());
        for (var i = 0; i < 10; i++)
            await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PairingCodeInvalid, await client.TryPairAsync($"WRONG-{i}"));

        await TestWorld.AssertRefusedAsync(HttpStatusCode.TooManyRequests, ErrorCode.TooManyPairingAttempts, await client.TryPairAsync("WRONG-X"));
    }

    [Fact]
    public async Task Tokens_AreStoredOnlyAsHashAndNeverLogged()
    {
        var user = await _world.NewUserAsync();
        var code = await _world.PairingCodeAsync(user);
        var client = new ReferenceClient(_app.CreateClient());
        await client.PairAsync(code);
        await client.SetPrintersAsync(Office);
        await client.PollAsync();
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var downloadToken = await client.AcceptAsync(job.Id);

        var device = await _world.DbAsync(db => db.Devices.AsNoTracking().SingleAsync(d => d.Id == client.Id, Ct));
        // Calculated here on purpose: the function of the server would confirm itself.
        Assert.Equal(Sha256(client.Token), device.TokenHash);
        Assert.Equal(Sha256(downloadToken), (await _world.RowAsync(job.Id)).DownloadTokenHash);
        Assert.NotEmpty(_app.Log);
        Assert.DoesNotContain(_app.Log, l => l.Contains(client.Token) || l.Contains(downloadToken) || l.Contains(code));
    }

    private static string Sha256(string text)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [Fact]
    public async Task PairingTheSameInstallationAgain_KeepsTheDeviceAndInvalidatesTheOldToken()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var (id, oldToken) = (client.Id, client.Token);

        await client.PairAsync(await _world.PairingCodeAsync(user));

        Assert.Equal(id, client.Id);
        await client.PollAsync();
        client.Token = oldToken;
        await AssertUnauthorizedAsync(client);
    }

    [Fact]
    public async Task SeveralUsersOfOneInstallation_HaveSeparateDevices()
    {
        var first = await _world.PairedClientAsync(await _world.NewUserAsync(), Office);
        var second = new ReferenceClient(_app.CreateClient()) { InstallationId = first.InstallationId };
        await second.PairAsync(await _world.PairingCodeAsync(await _world.NewUserAsync()));

        Assert.NotEqual(first.Id, second.Id);
        await first.PollAsync();
        await second.PollAsync();
    }

    [Fact]
    public async Task RenewedToken_ReplacesTheOldOneOnlyWithItsFirstUse()
    {
        var client = await _world.PairedClientAsync(await _world.NewUserAsync(), Office);
        var old = client.Token;
        var renewed = (await TestWorld.ReadAsync<DeviceTokenResponse>(await client.SendAsync(HttpMethod.Post, "token"))).Token;

        // If the answer was lost, the client keeps working with the old token.
        await client.PollAsync();

        client.Token = renewed;
        await client.PollAsync();
        client.Token = old;
        await AssertUnauthorizedAsync(client);
    }

    [Fact]
    public async Task Token_Expires()
    {
        var client = await _world.PairedClientAsync(await _world.NewUserAsync(), Office);
        _app.Time.Advance(TimeSpan.FromDays(181));
        await AssertUnauthorizedAsync(client);
    }

    [Fact]
    public async Task Revoking_WorksAtOnceAndEndsWaitingJobs()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var file = (await _world.RowAsync(job.Id)).FileName;
        var path = $"{PrintContract.UserPath}/devices/{client.Id}";
        using var stranger = _world.Web(await _world.NewUserAsync());
        using var owner = _world.Web(user);

        Assert.True(Assert.Single(await DevicesAsync(owner)).IsReady(Office.Name));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.NotFound, ErrorCode.DeviceNotFound, await stranger.DeleteAsync(path, Ct));
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync(path, Ct)).StatusCode);

        await AssertUnauthorizedAsync(client);
        Assert.Empty(await _world.TargetsAsync(user));
        Assert.Empty(await DevicesAsync(owner));
        var ended = await _world.JobAsync(user, job.Id);
        Assert.Equal((JobStatus.Failed, JobFailureReason.DeviceRemoved), (ended.Status, ended.Reason));
        Assert.False(_world.HasFile(file));
    }

    [Fact]
    public async Task InactiveUser_LosesAccessOfTheirDevice()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Hall);
        await _world.DeactivateAsync(user);

        await AssertUnauthorizedAsync(client);
        Assert.Empty(await _world.TargetsAsync(await _world.NewUserAsync()));
    }

    // ---------- Sharing and separation ----------

    [Fact]
    public async Task OwnPrinter_IsNeitherVisibleNorUsableForOthers()
    {
        var (owner, colleague) = (await _world.NewUserAsync(), await _world.NewUserAsync());
        var client = await _world.PairedClientAsync(owner, Office, Hall, Storage);

        Assert.Equal([Office.Name, Hall.Name], (await _world.TargetsAsync(owner)).Select(t => t.Printer));
        var target = Assert.Single(await _world.TargetsAsync(colleague));
        Assert.Equal((Hall.Name, false), (target.Printer, target.IsOwn));

        await _world.PrintAsync(colleague, client.Id, Hall.Name);
        foreach (var (user, printer) in new[] { (colleague, Office.Name), (owner, Storage.Name), (owner, "Unknown") })
        {
            await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PrinterUnavailable,
                await _world.TryPrintAsync(user, client.Id, printer));
        }
    }

    [Fact]
    public async Task WithdrawnSharing_PreventsAWaitingJob()
    {
        var (owner, colleague) = (await _world.NewUserAsync(), await _world.NewUserAsync());
        var client = await _world.PairedClientAsync(owner, Hall);
        var job = await _world.PrintAsync(colleague, client.Id, Hall.Name);
        await client.SetPrintersAsync(Hall with { Sharing = PrinterSharing.Owner });

        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PrinterNotShared, await client.TryAcceptAsync(job.Id));
        Assert.Equal(JobFailureReason.PrinterNotShared, (await _world.JobAsync(colleague, job.Id)).Reason);
    }

    [Fact]
    public async Task OtherGroup_IsExcluded()
    {
        var client = await _world.PairedClientAsync(await _world.NewUserAsync(Guid.NewGuid().ToString()), Hall);
        var user = await _world.NewUserAsync();

        Assert.Empty(await _world.TargetsAsync(user));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PrinterUnavailable,
            await _world.TryPrintAsync(user, client.Id, Hall.Name));
    }

    [Fact]
    public async Task OtherDevice_CannotReachTheJob()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var other = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var downloadToken = await client.AcceptAsync(job.Id);

        Assert.Empty(await other.PollAsync());
        foreach (var response in new[]
                 {
                     await other.TryAcceptAsync(job.Id),
                     await other.SendAsync(HttpMethod.Get, $"jobs/{job.Id}/file", downloadToken: downloadToken),
                     await other.AcknowledgeAsync(job.Id, false, null),
                 })
        {
            await TestWorld.AssertRefusedAsync(HttpStatusCode.NotFound, ErrorCode.JobNotFound, response);
        }
    }

    [Fact]
    public async Task SignInsOfPageAndDevice_AreSeparate()
    {
        var client = await _world.PairedClientAsync(await _world.NewUserAsync(), Office);
        using var web = _world.Web(await _world.NewUserAsync());

        // The sign-in of a page does not open the device endpoints, and a device is no user.
        web.DefaultRequestHeaders.Add(PrintContract.VersionHeader, "1");
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Unauthorized, ErrorCode.DeviceTokenInvalid,
            await web.GetAsync($"{PrintContract.DevicePath}/jobs", Ct));
        using var anonymous = _app.CreateClient();
        anonymous.DefaultRequestHeaders.Authorization = new("Bearer", client.Token);
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Unauthorized, ErrorCode.NotSignedIn,
            await anonymous.GetAsync($"{PrintContract.UserPath}/targets", Ct));

        // Without the own header even a signed-in browser triggers nothing.
        web.DefaultRequestHeaders.Remove(PrintContract.RequestHeader);
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.RequestHeaderMissing,
            await web.PostAsync($"{PrintContract.UserPath}/pairing-codes", null, Ct));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.RequestHeaderMissing,
            await web.DeleteAsync($"{PrintContract.UserPath}/devices/{client.Id}", Ct));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2")]
    public async Task OtherContractVersion_IsRefused(string? version)
    {
        using var http = _app.CreateClient();
        if (version is not null)
            http.DefaultRequestHeaders.Add(PrintContract.VersionHeader, version);
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.ContractUnsupported,
            await http.GetAsync($"{PrintContract.DevicePath}/jobs", Ct));
    }

    [Fact]
    public async Task InvalidContent_IsRefused()
    {
        var client = await _world.PairedClientAsync(await _world.NewUserAsync(), Office);
        foreach (var printers in new object[]
                 {
                     new[] { Office, Office },
                     new[] { new PrinterShare(" ", PrinterSharing.Owner) },
                     new[] { new PrinterShare(new string('x', 201), PrinterSharing.Owner) },
                     Enumerable.Range(0, 51).Select(i => new PrinterShare($"P{i}", PrinterSharing.None)).ToArray(),
                     new[] { new { name = "P", sharing = "everyone" } },
                     "text",
                 })
        {
            await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.InvalidRequest,
                await client.SendAsync(HttpMethod.Put, "printers", printers));
        }
    }

    // ---------- Course of a job ----------

    [Fact]
    public async Task Job_FromCreationToHandover()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name, title: " Report\u202E\r\n ");
        Assert.Equal((JobStatus.Waiting, "Report", true), (job.Status, job.Title, job.IsOpen));
        var row = await _world.RowAsync(job.Id);
        Assert.Equal((PrintJobSource.Application, "Test User"), (row.Source, row.UserName));
        Assert.True(_world.HasFile(row.FileName));

        await client.WorkAsync();

        Assert.Equal(TestApp.Document, Assert.Single(client.Prints));
        var after = await _world.JobAsync(user, job.Id);
        Assert.Equal((JobStatus.HandedOver, null, null), (after.Status, after.Reason, after.Message));
        Assert.Equal(DateTimeKind.Utc, after.FinishedAt!.Value.Kind);
        Assert.False(_world.HasFile(row.FileName));
        Assert.Empty(await client.PollAsync());
    }

    [Fact]
    public async Task SilentDevice_DisappearsAsTargetAndGetsItsJobsAfterItsReturn()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);

        _app.Time.Advance(TimeSpan.FromSeconds(13));
        Assert.Empty(await _world.TargetsAsync(user));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PrinterUnavailable,
            await _world.TryPrintAsync(user, client.Id, Office.Name));

        _app.Time.Advance(TimeSpan.FromMinutes(30));
        await client.WorkAsync();

        Assert.Single(client.Prints);
        Assert.Equal(JobStatus.HandedOver, (await _world.JobAsync(user, job.Id)).Status);
        Assert.NotEmpty(await _world.TargetsAsync(user));
    }

    [Theory]
    [InlineData(Crash.BeforePrinting, 0, JobStatus.Failed)]
    [InlineData(Crash.AfterPrinting, 1, JobStatus.HandedOver)]
    public async Task Crash_NeverLeadsToASecondCopy(Crash crash, int prints, JobStatus status)
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);

        await client.WorkAsync(crash);
        await client.WorkAsync();
        await client.WorkAsync();

        Assert.Equal(prints, client.Prints.Count);
        Assert.Equal(status, (await _world.JobAsync(user, job.Id)).Status);
    }

    [Fact]
    public async Task AfterTheStart_ThereIsNoSecondFileAndNoSecondPrintRun()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var sha = Assert.Single(await client.PollAsync()).Sha256;
        await client.DownloadAsync(job.Id);
        var run = Guid.NewGuid();

        await TestWorld.AssertRefusedAsync(HttpStatusCode.Conflict, ErrorCode.ReceiptMismatch, await client.AcknowledgeAsync(job.Id, true, run));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Conflict, ErrorCode.NotStarted, await client.AcknowledgeAsync(job.Id, true, null));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.ChecksumMismatch,
            await client.StartAsync(job.Id, run, new string('0', 64)));
        Assert.Equal(HttpStatusCode.NoContent, (await client.StartAsync(job.Id, run, sha)).StatusCode);
        // Repetition after a lost answer.
        Assert.Equal(HttpStatusCode.NoContent, (await client.StartAsync(job.Id, run, sha)).StatusCode);

        await TestWorld.AssertRefusedAsync(HttpStatusCode.Conflict, ErrorCode.AlreadyStarted, await client.StartAsync(job.Id, Guid.NewGuid(), sha));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Conflict, ErrorCode.AlreadyStarted, await client.TryAcceptAsync(job.Id));
        Assert.Equal(run, Assert.Single(await client.PollAsync()).PrintRunId);
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Conflict, ErrorCode.ReceiptMismatch,
            await client.AcknowledgeAsync(job.Id, true, Guid.NewGuid()));
    }

    [Fact]
    public async Task SimultaneousStarts_AllowOnlyOnePrintRun()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var sha = Assert.Single(await client.PollAsync()).Sha256;
        await client.AcceptAsync(job.Id);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => client.StartAsync(job.Id, Guid.NewGuid(), sha)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.NoContent);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.NoContent), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
    }

    [Fact]
    public async Task MissingReceipt_IsReportedAsUnknownAndMayBeDeliveredLater()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        await client.WorkAsync(Crash.AfterPrinting);
        var run = (await _world.RowAsync(job.Id)).PrintRunId;

        _app.Time.Advance(TimeSpan.FromMinutes(6));
        var unknown = await _world.JobAsync(user, job.Id);
        Assert.Equal((JobStatus.Failed, JobFailureReason.OutcomeUnknown), (unknown.Status, unknown.Reason));
        Assert.Equal(AmHitzText.Describe(JobFailureReason.OutcomeUnknown), unknown.Message);
        await _world.CleanUpAsync();
        Assert.Equal(JobStatus.Failed, (await _world.RowAsync(job.Id)).Status);

        Assert.Equal(HttpStatusCode.NoContent, (await client.AcknowledgeAsync(job.Id, true, run)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.AcknowledgeAsync(job.Id, true, run)).StatusCode);
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Conflict, ErrorCode.ReceiptMismatch, await client.AcknowledgeAsync(job.Id, false, run));
        var corrected = await _world.JobAsync(user, job.Id);
        Assert.Equal((JobStatus.HandedOver, null), (corrected.Status, corrected.Reason));
    }

    [Fact]
    public async Task PrintError_ReachesTheUserWithItsDetail()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        await client.DownloadAsync(job.Id);

        (await client.AcknowledgeAsync(job.Id, false, null, JobFailureReason.PrinterRejected, "Out of paper\u202E\r\n")).EnsureSuccessStatusCode();

        var after = await _world.JobAsync(user, job.Id);
        Assert.Equal((JobStatus.Failed, JobFailureReason.PrinterRejected), (after.Status, after.Reason));
        Assert.Equal($"{AmHitzText.Describe(JobFailureReason.PrinterRejected)} (Out of paper)", after.Message);
    }

    [Fact]
    public async Task DownloadToken_WorksOnceAndBrieflyAndCanBeRenewedOnlyAFewTimes()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var path = $"jobs/{job.Id}/file";

        var first = await client.AcceptAsync(job.Id);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(HttpMethod.Get, path, downloadToken: first)).StatusCode);
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.DownloadTokenInvalid,
            await client.SendAsync(HttpMethod.Get, path, downloadToken: first));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.InvalidRequest, await client.SendAsync(HttpMethod.Get, path));

        var second = await client.AcceptAsync(job.Id);
        _app.Time.Advance(TimeSpan.FromSeconds(61));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.DownloadTokenInvalid,
            await client.SendAsync(HttpMethod.Get, path, downloadToken: second));

        for (var i = 3; i <= 5; i++)
            await client.AcceptAsync(job.Id);
        await TestWorld.AssertRefusedAsync(HttpStatusCode.TooManyRequests, ErrorCode.TooManyDownloads, await client.TryAcceptAsync(job.Id));
        Assert.Equal(JobFailureReason.TooManyDownloads, (await _world.JobAsync(user, job.Id)).Reason);
    }

    [Fact]
    public async Task SameKey_CreatesOnlyOneJob()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office, Hall);
        var key = Guid.NewGuid();

        var simultaneous = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _world.PrintAsync(user, client.Id, Office.Name, key)));
        var later = await _world.PrintAsync(user, client.Id, Hall.Name, key);

        Assert.Single(simultaneous.Append(later).Select(j => j.Id).Distinct());
        Assert.Equal(Office.Name, later.Printer);
        Assert.Single(await client.PollAsync());
        Assert.Equal(1, await _world.DbAsync(db => db.Jobs.CountAsync(j => j.IdempotencyKey == key, Ct)));

        var colleague = await _world.NewUserAsync();
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Conflict, ErrorCode.IdempotencyKeyInUse,
            await _world.TryPrintAsync(colleague, client.Id, Hall.Name, key));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.InvalidRequest,
            await _world.TryPrintAsync(user, client.Id, Office.Name, Guid.Empty));
    }

    [Fact]
    public async Task TooManyJobsPerMinute_AreRefused()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        for (var i = 0; i < new AmHitzServerOptions().MaxJobsPerUserAndMinute; i++)
            await _world.PrintAsync(user, client.Id, Office.Name);

        await TestWorld.AssertRefusedAsync(HttpStatusCode.TooManyRequests, ErrorCode.TooManyJobs,
            await _world.TryPrintAsync(user, client.Id, Office.Name));
        _app.Time.Advance(TimeSpan.FromSeconds(61));
        await client.PollAsync();
        await _world.PrintAsync(user, client.Id, Office.Name);
    }

    [Fact]
    public async Task DocumentThatIsNoPdf_LeavesNothingBehind()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var files = _world.Files();
        var print = _app.Services.GetRequiredService<IPrintService>();
        var request = new PrintRequest(client.Id, Office.Name, Guid.NewGuid(), "x");
        var amHitzUser = new AmHitzUser(user.Identity, user.Name, "");

        var error = await Assert.ThrowsAsync<AmHitzException>(
            () => print.PrintAsync(amHitzUser, request, (s, ct) => s.WriteAsync("<html>"u8.ToArray(), ct).AsTask(), Ct));
        Assert.Equal(ErrorCode.NotPdf, error.Code);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => print.PrintAsync(amHitzUser, request, (_, _) => throw new InvalidOperationException("report failed"), Ct));

        Assert.Equal(files, _world.Files());
        Assert.Empty(await client.PollAsync());
    }

    // ---------- Cleanup, restart, spare server ----------

    [Fact]
    public async Task JobNobodyFetches_ExpiresAndItsFileDisappears()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var file = (await _world.RowAsync(job.Id)).FileName;

        await _world.CleanUpAsync();
        Assert.True(_world.HasFile(file));

        _app.Time.Advance(TimeSpan.FromMinutes(121));
        // Shown correctly even before the cleanup, and no longer delivered.
        Assert.Equal(JobStatus.Expired, (await _world.JobAsync(user, job.Id)).Status);
        Assert.Empty(await client.PollAsync());
        await _world.CleanUpAsync();

        Assert.Equal(JobStatus.Expired, (await _world.RowAsync(job.Id)).Status);
        Assert.False(_world.HasFile(file));
    }

    [Fact]
    public async Task Cleanup_RemovesOrphanedFilesButNeitherFreshNorForeignOnes()
    {
        await _world.PairedClientAsync(await _world.NewUserAsync(), Office);
        Directory.CreateDirectory(_app.StoragePath);
        var orphan = Path.Combine(_app.StoragePath, $"{Guid.NewGuid():N}.pdf");
        var foreign = Path.Combine(_app.StoragePath, "Notes.pdf");
        File.WriteAllText(orphan, "x");
        File.WriteAllText(foreign, "x");
        File.SetLastWriteTimeUtc(orphan, _app.Time.GetUtcNow().UtcDateTime.AddMinutes(-1));

        await _world.CleanUpAsync();
        Assert.True(File.Exists(orphan));

        _app.Time.Advance(TimeSpan.FromMinutes(16));
        await _world.CleanUpAsync();
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(foreign));
        File.Delete(foreign);
    }

    [Fact]
    public async Task MissingFile_IsVisibleAndNotDelivered()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        File.Delete(Path.Combine(_app.StoragePath, (await _world.RowAsync(job.Id)).FileName));

        var shown = await _world.JobAsync(user, job.Id);
        Assert.Equal((JobStatus.Failed, JobFailureReason.FileMissing), (shown.Status, shown.Reason));
        Assert.Empty(await client.PollAsync());
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Gone, ErrorCode.FileMissing, await client.TryAcceptAsync(job.Id));
        Assert.Equal(JobStatus.Failed, (await _world.RowAsync(job.Id)).Status);
    }

    [Fact]
    public async Task ServerWithoutDevices_DoesNotWriteToTheDatabase()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        _app.Time.Advance(TimeSpan.FromMinutes(121));

        // Fresh state, as on a server that no device has contacted yet.
        var activity = ActivatorUtilities.CreateInstance<Activity>(_app.Services);
        using var service = ActivatorUtilities.CreateInstance<CleanupService>(_app.Services, activity);
        await service.CleanUpAsync(Ct);

        Assert.Equal(JobStatus.Waiting, (await _world.RowAsync(job.Id)).Status);
    }

    [Fact]
    public async Task Subscribers_LearnOfNewAndSilentDevices()
    {
        var activity = _app.Services.GetRequiredService<Activity>();
        activity.ReportInactive();
        var client = await _world.PairedClientAsync(await _world.NewUserAsync(), Office);
        var events = _app.Services.GetRequiredService<IAmHitzEvents>();
        var count = 0;
        void Fail(string id) => throw new InvalidOperationException("broken page");
        void Count(string id) => count += id == _world.GroupId ? 1 : 0;
        events.Changed += Fail;
        events.Changed += Count;

        await client.PollAsync();
        activity.ReportInactive();
        Assert.Equal(0, count);

        _app.Time.Advance(TimeSpan.FromSeconds(13));
        activity.ReportInactive();
        activity.ReportInactive();
        Assert.Equal(1, count);

        await client.PollAsync();
        Assert.Equal(2, count);
        events.Changed -= Fail;
        events.Changed -= Count;
    }

    // ---------- Write gate and deletion by the host ----------

    [Fact]
    public async Task ClosedGate_RefusesChangesButKeepsReadingAndTheCode()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var code = await _world.PairingCodeAsync(user);
        var other = new ReferenceClient(_app.CreateClient());
        _app.Time.Advance(TimeSpan.FromMinutes(6));
        try
        {
            _app.Gate.Refused = _ => true;

            Assert.Single(await client.PollAsync());
            Assert.NotEmpty(await _world.TargetsAsync(user));
            using var web = _world.Web(user);
            foreach (var response in new[]
                     {
                         await _world.TryPrintAsync(user, client.Id, Office.Name),
                         await client.TryAcceptAsync(job.Id),
                         await client.SendAsync(HttpMethod.Put, "printers", new List<PrinterShare>()),
                         await client.SendAsync(HttpMethod.Post, "token"),
                         await other.TryPairAsync(code),
                         await web.PostAsync($"{PrintContract.UserPath}/pairing-codes", null, Ct),
                         await web.DeleteAsync($"{PrintContract.UserPath}/devices/{client.Id}", Ct),
                     })
            {
                await TestWorld.AssertRefusedAsync(HttpStatusCode.Locked, ErrorCode.WriteRefused, response);
            }

            _app.Time.Advance(TimeSpan.FromMinutes(121));
            await _world.CleanUpAsync();
            Assert.Equal(JobStatus.Waiting, (await _world.RowAsync(job.Id)).Status);
            _app.Time.Advance(TimeSpan.FromMinutes(-121));
        }
        finally
        {
            _app.Gate.Refused = _ => false;
        }

        await other.PairAsync(code);
    }

    [Fact]
    public async Task ClosedGate_KeepsRowsFilesAndActivityFromMaintenanceAndCleanup()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var file = (await _world.RowAsync(job.Id)).FileName;
        var orphan = $"{Guid.NewGuid():N}.pdf";
        File.WriteAllText(Path.Combine(_app.StoragePath, orphan), "x");
        File.SetLastWriteTimeUtc(Path.Combine(_app.StoragePath, orphan), _app.Time.GetUtcNow().UtcDateTime.AddMinutes(-20));
        var maintenance = _app.Services.GetRequiredService<IAmHitzMaintenance>();
        try
        {
            _app.Gate.Refused = o => o is AmHitzOperation.DeleteData or AmHitzOperation.Cleanup;
            foreach (var delete in new Func<TestDb, Task>[]
                     {
                         db => maintenance.DeleteJobsAsync(db, _world.GroupId, Ct),
                         db => maintenance.DeleteGroupAsync(db, _world.GroupId, Ct),
                         db => maintenance.DeleteUserAsync(db, user.Id, Ct),
                     })
            {
                var error = await Assert.ThrowsAsync<AmHitzException>(() => _world.DbAsync(async db =>
                {
                    await delete(db);
                    return 0;
                }));
                Assert.Equal((ErrorCode.WriteRefused, "standby"), (error.Code, error.Detail));
            }

            await _world.CleanUpAsync();
            Assert.Equal(JobStatus.Waiting, (await _world.RowAsync(job.Id)).Status);
            Assert.True(_world.HasFile(file));
            Assert.True(_world.HasFile(orphan));
            Assert.NotEmpty(await _world.TargetsAsync(user));
        }
        finally
        {
            _app.Gate.Refused = _ => false;
        }

        await _world.CleanUpAsync();
        Assert.True(_world.HasFile(file));
        Assert.False(_world.HasFile(orphan));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletingAGroup_TakesPartInTheTransactionOfTheHost(bool commit)
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var file = (await _world.RowAsync(job.Id)).FileName;
        var stranger = await _world.NewUserAsync(Guid.NewGuid().ToString());
        var foreignClient = await _world.PairedClientAsync(stranger, Office);

        await _world.DbAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            await _app.Services.GetRequiredService<IAmHitzMaintenance>().DeleteGroupAsync(db, _world.GroupId, Ct);
            if (commit)
                await transaction.CommitAsync(Ct);
            return 0;
        });
        await _world.CleanUpAsync();

        Assert.Equal(!commit, _world.HasFile(file));
        Assert.Equal(!commit, await _world.DbAsync(db => db.Jobs.AnyAsync(j => j.Id == job.Id, Ct)));
        Assert.Equal(commit ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, (await client.TryPollAsync()).StatusCode);
        await foreignClient.PollAsync();
    }

    [Fact]
    public async Task DeletingAUser_RemovesTheirDevicesAndKeepsTheHistory()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var started = await _world.PrintAsync(user, client.Id, Office.Name);
        await client.WorkAsync(Crash.AfterPrinting);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);

        await _world.DbAsync(async db =>
        {
            await _app.Services.GetRequiredService<IAmHitzMaintenance>().DeleteUserAsync(db, user.Id, Ct);
            return 0;
        });

        // Nobody polls any more, and still neither the job nor its file stays open.
        var row = await _world.RowAsync(job.Id);
        Assert.Equal(("Test User", JobStatus.Failed, JobFailureReason.DeviceRemoved), (row.UserName, row.Status, row.Reason));
        Assert.NotNull(row.FinishedAt);
        var ofStarted = await _world.RowAsync(started.Id);
        Assert.Equal((JobStatus.Failed, JobFailureReason.OutcomeUnknown), (ofStarted.Status, ofStarted.Reason));
        await _world.CleanUpAsync();
        Assert.False(_world.HasFile(row.FileName));
        await AssertUnauthorizedAsync(client);
    }

    [Fact]
    public async Task DeletingJobs_KeepsTheDevices()
    {
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office);
        var job = await _world.PrintAsync(user, client.Id, Office.Name);
        var file = (await _world.RowAsync(job.Id)).FileName;

        await _world.DbAsync(async db =>
        {
            await _app.Services.GetRequiredService<IAmHitzMaintenance>().DeleteJobsAsync(db, _world.GroupId, Ct);
            return 0;
        });
        await _world.CleanUpAsync();

        Assert.False(_world.HasFile(file));
        Assert.Empty(await client.PollAsync());
    }

    // ---------- Test page ----------

    [Fact]
    public async Task TestPage_NamesPrinterAndDeviceAndHasTrueDimensions()
    {
        var longName = "Printer in the meeting room " + new string('x', 150);
        var user = await _world.NewUserAsync();
        var client = await _world.PairedClientAsync(user, Office, new(longName, PrinterSharing.Owner), Storage);

        var job = await TestWorld.ReadAsync<PrintJobInfo>(await _world.TryPrintTestPageAsync(user, client.Id, Office.Name));
        Assert.Equal("Test page", job.Title);
        Assert.Equal(PrintJobSource.TestPage, (await _world.RowAsync(job.Id)).Source);
        await TestWorld.ReadAsync<PrintJobInfo>(await _world.TryPrintTestPageAsync(user, client.Id, longName));
        await client.WorkAsync();

        Assert.Equal(2, client.Prints.Count);
        foreach (var print in client.Prints)
        {
            using var document = PdfDocument.Open(print, new ParsingOptions { UseLenientParsing = false });
            var page = Assert.Single(document.GetPages());
            Assert.Equal(210, Mm(page.Width), 0.1);
            Assert.Equal(297, Mm(page.Height), 0.1);

            // No text runs over the frame, which lies 20 mm from the edge.
            Assert.All(page.Letters, l => Assert.InRange(Mm(l.BoundingBox.Right), 20, 190));
            Assert.Contains("Device: Test computer", page.Text);
            Assert.Contains("ÄÖÜ äöü ß, 12,345.67 €", page.Text);
            var shapes = page.Paths.Select(p => p.GetBoundingRectangle()).OfType<PdfRectangle>().ToList();
            Assert.Contains(shapes, s => IsAbout(s.Left, 20) && IsAbout(s.Bottom, 20) && IsAbout(s.Width, 170) && IsAbout(s.Height, 257));
            Assert.Contains(shapes, s => IsAbout(s.Width, 100) && Mm(s.Height) < 1);
            Assert.Contains(shapes, s => IsAbout(s.Height, 100) && Mm(s.Width) < 1);
        }

        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PrinterUnavailable,
            await _world.TryPrintTestPageAsync(user, client.Id, Storage.Name));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PrinterUnavailable,
            await _world.TryPrintTestPageAsync(await _world.NewUserAsync(), client.Id, Office.Name));

        static double Mm(double points) => points / 72 * 25.4;
        static bool IsAbout(double points, double millimetres) => Math.Abs(Mm(points) - millimetres) < 0.1;
    }

    private static async Task AssertUnauthorizedAsync(ReferenceClient client)
        => await TestWorld.AssertRefusedAsync(HttpStatusCode.Unauthorized, ErrorCode.DeviceTokenInvalid, await client.TryPollAsync());

    private static async Task<List<PrintDeviceInfo>> DevicesAsync(HttpClient web)
        => await TestWorld.ReadAsync<List<PrintDeviceInfo>>(await web.GetAsync($"{PrintContract.UserPath}/devices", Ct));
}
