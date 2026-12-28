using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AmHitz.Client;

namespace AmHitz.Tests;

/// <summary>Print client against the real server part: polling, reconnection, crash and repetition.</summary>
public sealed class PrintClientTests(TestApp app) : IClassFixture<TestApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Job_IsPrintedAndReportedAsHandedOver()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();

        Assert.Equal(TimeSpan.FromSeconds(4), await computer.StepAsync());

        var print = Assert.Single(computer.Printer.Prints);
        Assert.Equal((TestComputer.Hall, job.Title), (print.Printer, print.Title));
        Assert.Equal(TestApp.Document, print.Pdf);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
        var local = computer.Local(job);
        Assert.Equal((LocalJobStatus.HandedOver, false, null), (local.Status, local.ReceiptPending, local.Message));

        await computer.StepAsync();
        Assert.Single(computer.Printer.Prints);
    }

    [Fact]
    public async Task JobWithAnUnknownStatus_IsLeftAloneAndDoesNotHoldUpTheOthers()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var strange = await computer.PrintAsync();
        var normal = await computer.PrintAsync(TestComputer.Office);
        computer.Connection.Intervention = async (path, response) =>
        {
            if (!path.EndsWith("/device/jobs"))
                return;

            var list = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
            foreach (var job in list["jobs"]!.AsArray().Where(j => (Guid)j!["id"]! == strange.Id))
                job!["status"] = "somethingNew";
            response.Content = JsonContent.Create(list);
        };

        Assert.Equal(TimeSpan.FromSeconds(4), await computer.StepAsync());
        Assert.Equal(TestComputer.Office, Assert.Single(computer.Printer.Prints).Printer);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(normal)).Status);
        Assert.Equal(JobStatus.Waiting, (await computer.OnServerAsync(strange)).Status);

        computer.Connection.Intervention = null;
        await computer.StepAsync();
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(strange)).Status);
    }

    [Fact]
    public async Task WithoutConnection_TheIntervalGrowsAndJobsArriveAfterTheReturn()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        computer.Connection.IsBroken = _ => true;
        var job = await computer.PrintAsync();

        var intervals = new List<double>();
        for (var i = 0; i < 6; i++)
            intervals.Add((await computer.StepAsync())!.Value.TotalSeconds);

        Assert.Equal([8, 16, 32, 60, 60, 60], intervals);
        var state = computer.Client.State;
        Assert.Equal((ConnectionStatus.Disconnected, "The server cannot be reached."), (state.Connection, state.Message));
        Assert.Equal(TimeSpan.FromSeconds(60), state.RetryIn);
        Assert.Empty(computer.Printer.Prints);

        computer.Connection.IsBroken = _ => false;
        Assert.Equal(TimeSpan.FromSeconds(4), await computer.StepAsync());

        Assert.Equal(ConnectionStatus.Connected, computer.Client.State.Connection);
        Assert.Single(computer.Printer.Prints);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
    }

    [Fact]
    public async Task TooManyRequests_WaitsAtLeastOneMinute()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        computer.Connection.Intervention = (_, response) =>
        {
            response.StatusCode = HttpStatusCode.TooManyRequests;
            return Task.CompletedTask;
        };

        Assert.Equal(TimeSpan.FromSeconds(60), await computer.StepAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrashAfterTheHandover_OnlySendsTheReceipt(bool afterTheServerDeadline)
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        computer.Connection.IsBroken = path => path.EndsWith("/receipt");
        await computer.StepAsync();
        Assert.Single(computer.Printer.Prints);
        Assert.True(computer.Local(job).ReceiptPending);

        if (afterTheServerDeadline)
        {
            app.Time.Advance(TimeSpan.FromMinutes(6));
            await computer.World.CleanUpAsync();
            Assert.Equal(JobFailureReason.OutcomeUnknown, (await computer.OnServerAsync(job)).Reason);
        }

        computer.Start();
        await computer.StepAsync();

        Assert.Single(computer.Printer.Prints);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
        Assert.False(computer.Local(job).ReceiptPending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrashDuringTheHandover_ReportsUnknownAndDoesNotPrintAgain(bool afterTheServerDeadline)
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        computer.Printer.Block(TestComputer.Hall);
        var job = await computer.PrintAsync();
        await computer.Client.StepAsync(Ct);
        await TestComputer.WaitAsync(() => computer.Printer.Prints.Count == 1);
        if (afterTheServerDeadline)
        {
            app.Time.Advance(TimeSpan.FromMinutes(6));
            await computer.World.CleanUpAsync();
        }

        computer.Start();
        await computer.StepAsync();
        await computer.StepAsync();

        Assert.Single(computer.Printer.Prints);
        var onServer = await computer.OnServerAsync(job);
        Assert.Equal((JobStatus.Failed, JobFailureReason.OutcomeUnknown), (onServer.Status, onServer.Reason));
        Assert.Equal((LocalJobStatus.Failed, JobFailureReason.OutcomeUnknown), (computer.Local(job).Status, computer.Local(job).Reason));
    }

    [Fact]
    public async Task CrashBeforeTheHandover_ReportsThatNothingWasPrinted()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        computer.Connection.Intervention = (path, _) =>
        {
            // The server has recorded the start, the client dies before the handover.
            if (path.EndsWith("/start"))
                computer.Client.Store.Dispose();
            return Task.CompletedTask;
        };
        await computer.Client.StepAsync(Ct);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => computer.Client.WhenIdleAsync());
        Assert.NotNull((await computer.World.RowAsync(job.Id)).PrintRunId);

        computer.Start();
        await computer.StepAsync();

        Assert.Empty(computer.Printer.Prints);
        var onServer = await computer.OnServerAsync(job);
        Assert.Equal((JobStatus.Failed, JobFailureReason.Interrupted), (onServer.Status, onServer.Reason));
    }

    [Fact]
    public async Task LostHistory_DoesNotLeadToASecondCopy()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        computer.Connection.IsBroken = path => path.EndsWith("/receipt");
        await computer.StepAsync();
        computer.Client.Store.Dispose();
        await File.WriteAllTextAsync(Path.Combine(computer.Folder, "jobs.json"), "[{ cut off", Ct);

        computer.Start();
        await computer.StepAsync();
        // The client knows nothing about the run, so it reports nothing.
        Assert.Equal(JobStatus.Started, (await computer.OnServerAsync(job)).Status);
        app.Time.Advance(TimeSpan.FromMinutes(6));
        await computer.World.CleanUpAsync();
        await computer.StepAsync();

        Assert.Single(computer.Printer.Prints);
        Assert.Equal(JobFailureReason.OutcomeUnknown, (await computer.OnServerAsync(job)).Reason);
        Assert.True(File.Exists(Path.Combine(computer.Folder, "jobs.json.damaged")));
    }

    [Theory]
    [InlineData("/accept")]
    [InlineData("/file")]
    [InlineData("/start")]
    [InlineData("/receipt")]
    public async Task LostAnswer_PrintsExactlyOnce(string pathEnd)
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        var lost = 0;
        computer.Connection.LosesAnswer = path => path.EndsWith(pathEnd) && Interlocked.Increment(ref lost) == 1;

        await computer.StepAsync();
        await computer.StepAsync();

        Assert.True(lost > 1);
        Assert.Single(computer.Printer.Prints);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
    }

    /// <summary>Only 204 confirms the start. The server has not heard of it, so nothing may go to the printer.</summary>
    [Fact]
    public async Task StartAnsweredBySomebodyElse_DoesNotPrint()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        computer.Connection.Replacement = path => path.EndsWith("/start") ? new HttpResponseMessage(HttpStatusCode.OK) : null;

        await computer.Client.StepAsync(Ct);
        await TestComputer.WaitAsync(() => computer.Connection.Requests.Count(r => r.Path.EndsWith("/start")) >= 2
            || computer.Local(job) is { IsFinished: true });

        Assert.Empty(computer.Printer.Prints);
        Assert.Equal(JobStatus.Accepted, (await computer.OnServerAsync(job)).Status);

        computer.Connection.Replacement = _ => null;
        await computer.Client.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Single(computer.Printer.Prints);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
    }

    [Fact]
    public async Task ReceiptAnsweredBySomebodyElse_StaysPending()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        computer.Connection.Replacement = path => path.EndsWith("/receipt") ? new HttpResponseMessage(HttpStatusCode.OK) : null;

        await computer.StepAsync();
        Assert.True(computer.Local(job).ReceiptPending);
        Assert.Equal(JobStatus.Started, (await computer.OnServerAsync(job)).Status);

        computer.Connection.Replacement = _ => null;
        await computer.StepAsync();
        await computer.StepAsync();
        Assert.False(computer.Local(job).ReceiptPending);
        Assert.Single(computer.Printer.Prints);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
    }

    /// <summary>While the server is being replaced, its proxy answers with statuses that AmHitz uses as well.</summary>
    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task ReceiptRefusedBySomebodyElse_IsSentAgainEvenAfterTheDeadline(HttpStatusCode status)
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        computer.Connection.Replacement = path => path.EndsWith("/receipt")
            ? new HttpResponseMessage(status) { Content = new StringContent("<html>") } : null;
        await computer.StepAsync();
        Assert.True(computer.Local(job).ReceiptPending);

        computer.Connection.IsBroken = _ => true;
        app.Time.Advance(TimeSpan.FromMinutes(6));
        await computer.StepAsync();
        Assert.Equal(JobFailureReason.OutcomeUnknown, (await computer.OnServerAsync(job)).Reason);

        computer.Connection.IsBroken = _ => false;
        computer.Connection.Replacement = _ => null;
        await computer.StepAsync();
        Assert.False(computer.Local(job).ReceiptPending);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
        Assert.Single(computer.Printer.Prints);
    }

    /// <summary>The code of a newer server is unknown here, but the refusal is still final.</summary>
    [Fact]
    public async Task ReceiptRefusedWithAnUnknownCode_IsNotRepeated()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        computer.Connection.Replacement = path => path.EndsWith("/receipt")
            ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { code = "fromTheFuture" }) } : null;

        await computer.StepAsync();
        Assert.False(computer.Local(job).ReceiptPending);
    }

    [Fact]
    public async Task ReceiptThatFails_DoesNotHoldUpTheOthers()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        computer.Connection.Replacement = path => path.EndsWith("/receipt") ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;
        var first = await computer.PrintAsync();
        var second = await computer.PrintAsync(TestComputer.Office);
        await computer.StepAsync();
        Assert.True(computer.Local(first).ReceiptPending);
        Assert.True(computer.Local(second).ReceiptPending);

        // The newest one is sent first.
        var newest = computer.Client.Jobs[0].Id;
        computer.Connection.Replacement = path => path.EndsWith($"{newest}/receipt") ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;
        app.Time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(TimeSpan.FromSeconds(8), await computer.StepAsync());

        Assert.Equal([newest], computer.Client.Jobs.Where(j => j.ReceiptPending).Select(j => j.Id));
    }

    [Fact]
    public async Task UnauthorizedBySomebodyElse_DoesNotEndThePairing()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        computer.Connection.Replacement = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        Assert.Equal(TimeSpan.FromSeconds(8), await computer.StepAsync());
        Assert.Equal(ConnectionStatus.Disconnected, computer.Client.State.Connection);

        computer.Connection.Replacement = _ => null;
        await computer.StepAsync();
        Assert.Equal(ConnectionStatus.Connected, computer.Client.State.Connection);

        computer.Connection.Replacement = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        Assert.False(await computer.Client.UnpairAsync(Ct));
    }

    /// <summary>A copied data folder: both clients have the same token, but only one knows about the print run.</summary>
    [Fact]
    public async Task ClientWithoutKnowledgeOfTheRun_LeavesTheReceiptToTheOther()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var copy = Directory.CreateDirectory(Path.Combine(computer.Folder, "copy")).FullName;
        File.Copy(Path.Combine(computer.Folder, "settings.json"), Path.Combine(copy, "settings.json"));
        var printer = new TestPrinter();
        using var other = new PrintClient(computer.Options with { DataDirectory = copy }, printer, new TestProtector(),
            new TestConnection { InnerHandler = app.CreateHandler() }, app.Time);

        computer.Printer.Block(TestComputer.Hall);
        var job = await computer.PrintAsync();
        await computer.Client.StepAsync(Ct);
        await TestComputer.WaitAsync(() => computer.Printer.Prints.Count == 1);

        for (var i = 0; i < 2; i++)
        {
            await other.StepAsync(Ct);
            await other.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }

        Assert.Equal(JobStatus.Started, (await computer.OnServerAsync(job)).Status);
        computer.Printer.Release();
        await computer.Client.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Single(computer.Printer.Prints);
        Assert.Empty(printer.Prints);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
    }

    [Fact]
    public async Task ChangedFile_IsNeverPrinted()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        computer.Connection.Intervention = async (path, response) =>
        {
            if (!path.EndsWith("/file"))
                return;
            var file = await response.Content.ReadAsByteArrayAsync(Ct);
            file[^1] ^= 1;
            response.Content = new ByteArrayContent(file);
        };

        for (var i = 0; i < 7; i++)
            await computer.StepAsync();

        Assert.Empty(computer.Printer.Prints);
        Assert.Equal(JobFailureReason.TooManyDownloads, (await computer.OnServerAsync(job)).Reason);
        Assert.Equal(5, computer.Connection.Requests.Count(r => r.Path.EndsWith("/file")));
        Assert.DoesNotContain(computer.Connection.Requests, r => r.Path.EndsWith("/start"));
        Assert.Equal(LocalJobStatus.Failed, computer.Local(job).Status);
    }

    [Fact]
    public async Task PrintError_AppearsInBothHistories()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        foreach (var (error, reason, detail) in new (Exception, JobFailureReason, string)[]
                 {
                     (new PrintOutputException(JobFailureReason.PrinterRejected, "out of paper"), JobFailureReason.PrinterRejected, "out of paper"),
                     (PrintOutputException.StoppedAfterPage(2, 5, new IOException()), JobFailureReason.OutcomeUnknown, "stopped after page 2 of 5"),
                     (new InvalidOperationException("surprise"), JobFailureReason.OutcomeUnknown, "surprise"),
                 })
        {
            computer.Printer.Error = error;
            var job = await computer.PrintAsync();
            await computer.StepAsync();

            var onServer = await computer.OnServerAsync(job);
            Assert.Equal((JobStatus.Failed, reason, $"{AmHitzText.Describe(reason)} ({detail})"), (onServer.Status, onServer.Reason, onServer.Message));
            Assert.Equal(onServer.Message, computer.Local(job).Message);
        }
    }

    [Fact]
    public async Task HangingPrinter_DoesNotHoldUpOthers()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        computer.Printer.Block(TestComputer.Hall);
        var hanging = await computer.PrintAsync();
        var behind = await computer.PrintAsync();
        var otherPrinter = await computer.PrintAsync(TestComputer.Office);

        await computer.Client.StepAsync(Ct);
        await TestComputer.WaitAsync(() => computer.Printer.Prints.Count == 2
            && computer.Client.Store.FindJob(otherPrinter.Id) is { IsFinished: true, ReceiptPending: false });

        // Further polls run but do not start the hanging job again.
        Assert.Equal(TimeSpan.FromSeconds(4), await computer.Client.StepAsync(Ct));
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(otherPrinter)).Status);
        Assert.Equal(JobStatus.Started, (await computer.OnServerAsync(hanging)).Status);
        Assert.Equal(JobStatus.Waiting, (await computer.OnServerAsync(behind)).Status);

        computer.Printer.Release();
        await computer.Client.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(3, computer.Printer.Prints.Count);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(behind)).Status);
        Assert.Equal(3, computer.Connection.Requests.Count(r => r.Path.EndsWith("/receipt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithdrawnSharingOrMissingPrinter_DoesNotPrint(bool sharingWithdrawn)
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        // The server has not heard of it yet when it delivers the job.
        computer.Connection.Intervention = (path, _) =>
        {
            if (!path.EndsWith("/jobs"))
                return Task.CompletedTask;
            if (sharingWithdrawn)
                computer.Client.Store.SetSharing(TestComputer.Hall, PrinterSharing.None);
            else
                computer.Printer.Names.Remove(TestComputer.Hall);
            return Task.CompletedTask;
        };

        await computer.StepAsync();

        Assert.Empty(computer.Printer.Prints);
        Assert.Equal(sharingWithdrawn ? JobFailureReason.PrinterNotShared : JobFailureReason.PrinterMissing,
            (await computer.OnServerAsync(job)).Reason);
    }

    [Fact]
    public async Task ExpiredJob_IsFinishedLocallyAsWell()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var job = await computer.PrintAsync();
        computer.Connection.IsBroken = path => path.EndsWith("/file");
        await computer.StepAsync();
        Assert.False(computer.Local(job).IsFinished);

        app.Time.Advance(TimeSpan.FromHours(3));
        computer.Connection.IsBroken = _ => false;
        await computer.StepAsync();

        Assert.Empty(computer.Printer.Prints);
        Assert.Equal(LocalJobStatus.Failed, computer.Local(job).Status);
    }

    [Fact]
    public async Task OtherContractVersion_DoesNotPrintAndDemandsAnUpdate()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        await computer.PrintAsync();
        computer.Connection.Intervention = async (path, response) =>
        {
            if (!path.EndsWith("/jobs"))
                return;
            var content = await response.Content.ReadFromJsonAsync<JobListResponse>(PrintContract.Json, Ct);
            response.Content = JsonContent.Create(content! with { Contract = PrintContract.Version + 1 }, options: PrintContract.Json);
        };

        Assert.Equal(TimeSpan.FromSeconds(60), await computer.StepAsync());

        Assert.Equal(ConnectionStatus.UpdateRequired, computer.Client.State.Connection);
        Assert.Equal(AmHitzText.Describe(ErrorCode.ContractUnsupported), computer.Client.State.Message);
        Assert.Empty(computer.Printer.Prints);

        // The other version answered only during an update of the server.
        computer.Connection.Intervention = null;
        await computer.StepAsync();
        Assert.Equal(ConnectionStatus.Connected, computer.Client.State.Connection);
        Assert.Single(computer.Printer.Prints);
    }

    [Fact]
    public async Task Running_FetchesJobsByItselfAndCompletesTheRunningPrint()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        computer.Printer.Block(TestComputer.Hall);
        var job = await computer.PrintAsync();
        var running = computer.Client.RunAsync(stop.Token);
        await TestComputer.WaitAsync(() => computer.Printer.Prints.Count == 1);

        await stop.CancelAsync();
        await Task.Delay(300, Ct);
        Assert.False(running.IsCompleted);
        computer.Printer.Release();
        await running.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
    }
}

/// <summary>Pairing, token and sharing.</summary>
public sealed class PairingTests(TestApp app) : IClassFixture<TestApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Pairing_StoresTheTokenOnlyProtected()
    {
        using var computer = new TestComputer(app);
        var code = await computer.World.PairingCodeAsync(await computer.World.NewUserAsync());
        await computer.Client.PairAsync(code, TestComputer.Address, ct: Ct);
        await computer.StepAsync();
        var token = computer.Connection.Requests[^1].Token!;
        Assert.Equal(64, token.Length);

        computer.Client.Store.Dispose();
        foreach (var file in Directory.GetFiles(computer.Folder))
        {
            var content = await File.ReadAllTextAsync(file, Ct);
            Assert.DoesNotContain(token, content);
            Assert.DoesNotContain(code, content);
        }

        // After a restart the stored data is enough.
        computer.Start();
        Assert.Equal(TimeSpan.FromSeconds(4), await computer.StepAsync());
        Assert.Equal(token, computer.Connection.Requests[^1].Token);

        // Copied files are of no use to another user.
        computer.Start(new TestProtector { Refuses = true });
        Assert.Null(computer.Client.Pairing);
        Assert.Null(await computer.StepAsync());
        Assert.Empty(computer.Connection.Requests);
        Assert.StartsWith("The stored device token cannot be read (Access denied)", computer.Client.State.Message);
    }

    [Fact]
    public async Task RefusedProtection_DoesNotPairAndDoesNotStopAnExistingPairing()
    {
        using var computer = new TestComputer(app);
        var protector = new TestProtector { Refuses = true };
        computer.Start(protector);

        var error = await Assert.ThrowsAsync<ServerException>(() => computer.PairAsync());
        Assert.Equal("The device token cannot be stored securely on this computer: Access denied.", error.Message);
        Assert.Null(computer.Client.Pairing);

        protector.Refuses = false;
        await computer.ReadyAsync();
        var token = computer.Connection.Requests[^1].Token;

        // The renewal that is due fails; the current token stays valid.
        app.Time.Advance(TimeSpan.FromDays(151));
        protector.Refuses = true;
        await computer.StepAsync();
        Assert.Contains(computer.Connection.Requests, r => r.Path.EndsWith("/token"));
        Assert.Equal((ConnectionStatus.Connected, null), (computer.Client.State.Connection, computer.Client.State.Message));
        await computer.StepAsync();
        Assert.Equal(ConnectionStatus.Connected, computer.Client.State.Connection);
        Assert.Equal(token, computer.Connection.Requests[^1].Token);
    }

    [Fact]
    public async Task WrongCode_DoesNotPairAndIsNotNamed()
    {
        using var computer = new TestComputer(app);

        var error = await Assert.ThrowsAsync<ServerException>(() => computer.Client.PairAsync("ABCD-2345", TestComputer.Address, ct: Ct));

        Assert.Equal((HttpStatusCode.Forbidden, ErrorCode.PairingCodeInvalid), (error.Status!.Value, error.Code!.Value));
        Assert.DoesNotContain("ABCD", error.ToString());
        Assert.Null(computer.Client.Pairing);
    }

    [Fact]
    public async Task UnencryptedConnection_NeedsExplicitConsent()
    {
        using var computer = new TestComputer(app);
        var address = new Uri("http://app.example.com/");
        await Assert.ThrowsAsync<ServerException>(() => computer.Client.PairAsync("ABCD-2345", address, ct: Ct));
        computer.Start(options: computer.Options with { Server = address });
        await Assert.ThrowsAsync<ServerException>(() => computer.Client.PairAsync("ABCD-2345", ct: Ct));
        Assert.Empty(computer.Connection.Requests);
    }

    [Fact]
    public async Task FixedServer_DropsAPairingWithAnotherOne()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        computer.Start(options: computer.Options with { Server = new Uri("http://localhost") });
        Assert.NotNull(computer.Client.Pairing);

        computer.Start(options: computer.Options with { Server = new Uri("https://other.example.com") });
        Assert.Null(computer.Client.Pairing);
        Assert.Equal(new Uri("https://other.example.com/"), computer.Client.LastServer);
        Assert.Null(await computer.StepAsync());
        Assert.Empty(computer.Connection.Requests);
    }

    [Fact]
    public async Task RevokedToken_StopsPollingUntilTheNextPairing()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using (var web = computer.World.Web(computer.User))
            (await web.DeleteAsync($"{PrintContract.UserPath}/devices/{computer.DeviceId}", Ct)).EnsureSuccessStatusCode();

        var running = computer.Client.RunAsync(stop.Token);
        await TestComputer.WaitAsync(() => computer.Client.State.Connection == ConnectionStatus.NotPaired);
        var requests = computer.Connection.Requests.Count;
        await Task.Delay(TimeSpan.FromSeconds(6), Ct);
        Assert.Equal(requests, computer.Connection.Requests.Count);
        Assert.Equal(AmHitzText.Describe(ErrorCode.DeviceTokenInvalid), computer.Client.State.Message);

        // The same user pairs again: polling continues by itself, the sharing still applies.
        await computer.PairAsync(computer.User);
        await TestComputer.WaitAsync(() => computer.Client.State.Connection == ConnectionStatus.Connected);
        Assert.Contains(TestComputer.Hall, await TargetsAsync(computer, computer.User));

        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public async Task Unpairing_RevokesOnTheServerAndDeletesTheToken()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var id = computer.DeviceId;

        Assert.True(await computer.Client.UnpairAsync(Ct));

        Assert.Null(computer.Client.Pairing);
        Assert.NotNull(await computer.World.DbAsync(async db => (await db.Devices.FindAsync([id], Ct))!.RevokedAt));

        await computer.PairAsync();
        computer.Connection.IsBroken = _ => true;
        Assert.False(await computer.Client.UnpairAsync(Ct));
        Assert.Null(computer.Client.Pairing);
    }

    [Fact]
    public async Task Sharing_StartsClosedAndAppliesOnlyToItsUser()
    {
        using var computer = new TestComputer(app);
        await computer.PairAsync();
        await computer.StepAsync();
        var colleague = await computer.World.NewUserAsync();
        Assert.All(computer.Client.GetPrinters(), p => Assert.Equal(PrinterSharing.None, p.Sharing));
        Assert.Empty(await TargetsAsync(computer, computer.User));

        computer.Client.SetSharing(TestComputer.Hall, PrinterSharing.Group);
        computer.Client.SetSharing(TestComputer.Office, PrinterSharing.Owner);
        await computer.StepAsync();
        Assert.Equal([TestComputer.Hall, TestComputer.Office], await TargetsAsync(computer, computer.User));
        Assert.Equal([TestComputer.Hall], await TargetsAsync(computer, colleague));

        // If another user pairs the same computer afterwards, they do not take over any sharing.
        await computer.PairAsync(colleague);
        await computer.StepAsync();
        Assert.All(computer.Client.GetPrinters(), p => Assert.Equal(PrinterSharing.None, p.Sharing));
        Assert.Empty(await TargetsAsync(computer, colleague));
    }

    [Fact]
    public async Task NewPairing_ReportsThePrintersEvenIfUnchanged()
    {
        using var computer = new TestComputer(app);
        for (var i = 0; i < 2; i++)
        {
            await computer.PairAsync();
            await computer.StepAsync();
            using var web = computer.World.Web(computer.User);
            var devices = await TestWorld.ReadAsync<List<PrintDeviceInfo>>(await web.GetAsync($"{PrintContract.UserPath}/devices", Ct));
            Assert.Equal(computer.Client.GetPrinters(), Assert.Single(devices).Printers);
        }
    }

    [Fact]
    public void SecondStart_IsRefused()
    {
        using var computer = new TestComputer(app);
        Assert.Throws<ClientAlreadyRunningException>(() => new PrintClient(computer.Options, computer.Printer, new TestProtector()));
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("a:b")]
    [InlineData("..")]
    [InlineData("")]
    public void UnsuitableAppId_IsRefused(string appId)
        => Assert.Throws<ArgumentException>(() => new PrintClient(
            new ClientOptions { AppId = appId, AppName = "x" }, new TestPrinter(), new TestProtector()));

    [Theory]
    [InlineData("app.example.com", "https://app.example.com/", true)]
    [InlineData(" https://app.example.com:8443/hv/ ", "https://app.example.com:8443/hv/", true)]
    [InlineData("https://app.example.com/hv?x=1#y", "https://app.example.com/hv/", true)]
    [InlineData("http://192.0.2.10:7080", "http://192.0.2.10:7080/", false)]
    [InlineData("http://localhost:7080", "http://localhost:7080/", true)]
    public void ServerAddress_IsNormalized(string input, string expected, bool isProtected)
    {
        Assert.True(ServerAddress.TryParse(input, out var address));
        Assert.Equal(expected, address.ToString());
        Assert.Equal(isProtected, ServerAddress.IsProtected(address));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://app.example.com")]
    [InlineData("https://user:secret@app.example.com")]
    public void ServerAddress_RefusesUnsuitableOnes(string input) => Assert.False(ServerAddress.TryParse(input, out _));

    [Theory]
    [InlineData("http://localhost/settings", HttpStatusCode.NotFound)]
    [InlineData("http://localhost/settings", HttpStatusCode.OK)]
    [InlineData("http://localhost/settings/printing", HttpStatusCode.Redirect)]
    public async Task Pairing_WithTheAddressOfAPage_FindsTheServer(string entered, HttpStatusCode status)
    {
        using var computer = new TestComputer(app);
        computer.Connection.Replacement = path => AnswerOfAPage(path, status);
        Assert.True(ServerAddress.TryParse(entered, out var address));

        var code = await computer.World.PairingCodeAsync(await computer.World.NewUserAsync());
        Assert.Equal(TestComputer.Address, (await computer.Client.PairAsync(code, address, ct: Ct)).Server);
        Assert.Equal(TestComputer.Address, computer.Client.LastServer);
        await computer.StepAsync();
        Assert.Equal(ConnectionStatus.Connected, computer.Client.State.Connection);
    }

    [Fact]
    public async Task Pairing_SearchesOnlyAfterAFinalAnswerOfSomebodyElse()
    {
        using var computer = new TestComputer(app);
        var page = new Uri(TestComputer.Address, "settings/");

        // Silence and temporary failures say nothing about the address.
        computer.Connection.IsBroken = _ => true;
        await FailAsync(page, null, 1);
        computer.Connection.IsBroken = _ => false;
        computer.Connection.Replacement = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        await FailAsync(page, HttpStatusCode.BadGateway, 1);

        // A refusal of AmHitz is final, also above the page.
        computer.Connection.Replacement = _ => null;
        await FailAsync(TestComputer.Address, HttpStatusCode.Forbidden, 1);
        computer.Connection.Replacement = path => AnswerOfAPage(path, HttpStatusCode.NotFound);
        await FailAsync(page, HttpStatusCode.Forbidden, 2);

        // Nothing there at all: the first answer counts.
        computer.Connection.Replacement = path => new HttpResponseMessage(
            path.StartsWith("/settings/") ? HttpStatusCode.NotFound : HttpStatusCode.MethodNotAllowed);
        await FailAsync(page, HttpStatusCode.NotFound, 2);

        // A fixed address comes from the developer and is not corrected.
        computer.Start(options: computer.Options with { Server = page });
        computer.Connection.Replacement = path => AnswerOfAPage(path, HttpStatusCode.NotFound);
        await FailAsync(null, HttpStatusCode.NotFound, 1);

        async Task FailAsync(Uri? server, HttpStatusCode? status, int requests)
        {
            var before = computer.Connection.Requests.Count;
            var error = await Assert.ThrowsAsync<ServerException>(() => computer.Client.PairAsync("ABCD-2345", server, ct: Ct));
            Assert.Equal((status, requests), (error.Status, computer.Connection.Requests.Count - before));
            Assert.Null(computer.Client.Pairing);
        }
    }

    private static HttpResponseMessage? AnswerOfAPage(string path, HttpStatusCode status)
        => path.StartsWith("/settings/") ? new HttpResponseMessage(status) { Content = new StringContent("<html></html>", null, "text/html") } : null;

    private static async Task<List<string>> TargetsAsync(TestComputer computer, TestUser user)
        => (await computer.World.TargetsAsync(user)).Where(t => t.DeviceId == computer.DeviceId).Select(t => t.Printer).Order().ToList();
}

/// <summary>With an application of its own, because the clock is moved by months.</summary>
public sealed class TokenRenewalTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public async Task PairingDuringTheRenewal_KeepsItsToken()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        app.Time.Advance(TimeSpan.FromDays(151));
        var paired = false;
        computer.Connection.Intervention = async (path, _) =>
        {
            if (!path.EndsWith("/token") || paired)
                return;
            paired = true;
            await computer.PairAsync();
        };
        await computer.StepAsync();
        Assert.True(paired);

        computer.Client.SetSharing(TestComputer.Hall, PrinterSharing.Owner);
        await computer.StepAsync();
        var job = await computer.PrintAsync();
        await computer.StepAsync();
        Assert.Single(computer.Printer.Prints);
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
    }

    [Fact]
    public async Task Token_IsRenewedBeforeItExpiresEvenIfAnAnswerIsLost()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        var first = computer.Connection.Requests[^1].Token;
        app.Time.Advance(TimeSpan.FromDays(149));
        await computer.StepAsync();
        Assert.DoesNotContain(computer.Connection.Requests, r => r.Path.EndsWith("/token"));

        app.Time.Advance(TimeSpan.FromDays(2));
        computer.Connection.LosesAnswer = path => path.EndsWith("/token");
        Assert.NotNull(await computer.StepAsync());
        await computer.StepAsync();
        Assert.Equal(ConnectionStatus.Connected, computer.Client.State.Connection);
        Assert.Equal(first, computer.Connection.Requests[^1].Token);
        Assert.Single(computer.Connection.Requests, r => r.Path.EndsWith("/token"));

        app.Time.Advance(TimeSpan.FromHours(2));
        computer.Connection.LosesAnswer = _ => false;
        await computer.StepAsync();
        computer.Start();
        await computer.StepAsync();
        Assert.Equal(ConnectionStatus.Connected, computer.Client.State.Connection);
        Assert.NotEqual(first, computer.Connection.Requests[^1].Token);

        // The new token is again valid for 180 days.
        app.Time.Advance(TimeSpan.FromDays(100));
        Assert.NotNull(await computer.StepAsync());

        // A computer that was switched off for too long has to be paired again.
        app.Time.Advance(TimeSpan.FromDays(181));
        Assert.Null(await computer.StepAsync());
        Assert.Equal(ConnectionStatus.NotPaired, computer.Client.State.Connection);
    }
}
