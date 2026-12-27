using System.Globalization;
using AmHitz.Client;
using AmHitz.Client.Terminal;
using AmHitz.PrintProgram;
using Spectre.Console;
using Spectre.Console.Testing;

namespace AmHitz.Tests;

/// <summary>Operation of the console against the test server, with key presses as at the screen.</summary>
public sealed class ConsoleTests(TestApp app) : IClassFixture<TestApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FirstStart_PairsSharesAPrinterAndShowsTheJob()
    {
        using var computer = new TestComputer(app);
        using var console = NewConsole();
        var user = await computer.World.NewUserAsync();

        console.Input.PushTextWithEnter("http://localhost");
        console.Input.PushTextWithEnter("AAAA-9999");
        console.Input.PushTextWithEnter("http://localhost");
        console.Input.PushTextWithEnter(await computer.World.PairingCodeAsync(user));
        // List: Done, Hall, Office, Storage. "Hall" gets "only me".
        console.Input.PushKey(ConsoleKey.DownArrow);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(ConsoleKey.DownArrow);
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(ConsoleKey.Escape);

        using var ui = new ConsoleInterface(console, computer.Client, computer.Options);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var client = computer.Client.RunAsync(stop.Token);
        var operation = ui.RunAsync(stop.Token);

        await TestComputer.WaitAsync(() => computer.Client.Store.GetSharing(TestComputer.Hall) == PrinterSharing.Owner
            && computer.Client.State.Connection == ConnectionStatus.Connected);
        Assert.Contains(AmHitzText.Describe(ErrorCode.PairingCodeInvalid)[..30], console.Output);
        Assert.Contains("Paired as Test User (Test Group).", console.Output);
        Assert.Equal(PrinterSharing.None, computer.Client.Store.GetSharing(TestComputer.Office));

        List<PrintTarget> targets = [];
        for (var i = 0; targets.Count == 0 && i < 100; i++)
        {
            await Task.Delay(100, Ct);
            targets = await computer.World.TargetsAsync(user);
        }

        Assert.Equal(TestComputer.Hall, Assert.Single(targets).Printer);
        var job = await computer.World.PrintAsync(user, computer.DeviceId, TestComputer.Hall);
        await TestComputer.WaitAsync(() => console.Output.Contains("Handed over to the printer"));
        Assert.Equal(JobStatus.HandedOver, (await computer.World.JobAsync(user, job.Id)).Status);

        console.Input.PushKey(ConsoleKey.Q);
        await operation.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await stop.CancelAsync();
        await client;

        // The client claims no printed page, and the token appears nowhere.
        Assert.DoesNotContain("printed", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(computer.Connection.Requests[^1].Token!, console.Output);
    }

    [Fact]
    public async Task UnencryptedServer_IsContactedOnlyAfterAQuestion()
    {
        using var computer = new TestComputer(app);
        using var console = NewConsole();
        console.Input.PushTextWithEnter("http://192.0.2.10:7080");
        console.Input.PushTextWithEnter("n");
        console.Input.PushTextWithEnter("https://app.example.com");
        console.Input.PushTextWithEnter("");

        using var ui = new ConsoleInterface(console, computer.Client, computer.Options);
        Assert.False(await ui.PairAsync(Ct));

        Assert.Contains("is not encrypted", console.Output);
        Assert.Empty(computer.Connection.Requests);
    }

    [Fact]
    public async Task FixedServer_IsNotAskedFor()
    {
        using var computer = new TestComputer(app);
        var options = computer.Options with { Server = TestComputer.Address };
        computer.Start(options: options);
        using var console = NewConsole();
        console.Input.PushTextWithEnter(await computer.World.PairingCodeAsync(await computer.World.NewUserAsync()));

        using var ui = new ConsoleInterface(console, computer.Client, options);
        Assert.True(await ui.PairAsync(Ct));
        Assert.DoesNotContain("Address of the server", console.Output);
    }

    [Fact]
    public async Task Failure_IsShownInOverviewAndHistory()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        using var console = NewConsole();
        computer.Printer.Error = new PrintOutputException(JobFailureReason.Other, "Tray [empty]\u001b[2J");
        await computer.PrintAsync();
        await computer.StepAsync();

        console.Input.PushKey(ConsoleKey.H);
        console.Input.PushKey(ConsoleKey.Spacebar);
        console.Input.PushKey(ConsoleKey.Q);
        using var ui = new ConsoleInterface(console, computer.Client, computer.Options);
        await ui.RunAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Contains("Job history", console.Output);
        Assert.Contains("Tray [empty]", console.Output);
        Assert.DoesNotContain("\u001b[2J", console.Output);
    }

    [Theory]
    [InlineData("en", ConsoleKey.U, "y", ConsoleKey.Q)]
    [InlineData("de", ConsoleKey.E, "j", ConsoleKey.B)]
    public async Task Unpairing_AsksAndDeletesThePairing(string language, ConsoleKey unpair, string yes, ConsoleKey quit)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        using var computer = await new TestComputer(app).ReadyAsync();
        using var console = NewConsole();
        console.Input.PushKey(unpair);
        console.Input.PushTextWithEnter("n");
        console.Input.PushKey(quit);
        using var ui = new ConsoleInterface(console, computer.Client, computer.Options);
        await ui.RunAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.NotNull(computer.Client.Pairing);

        console.Input.PushKey(unpair);
        console.Input.PushTextWithEnter(yes);
        console.Input.PushKey(quit);
        await ui.RunAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Null(computer.Client.Pairing);
    }

    [Fact]
    public async Task LineOutput_ReportsEveryChangeOnce()
    {
        using var computer = await new TestComputer(app).ReadyAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var text = new StringWriter();
        var output = LineOutput.RunAsync(TextWriter.Synchronized(text), computer.Client, stop.Token);
        var job = await computer.PrintAsync();
        await computer.StepAsync();
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        await stop.CancelAsync();
        await output;

        var lines = text.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines, l => l.EndsWith("Connected"));
        Assert.Single(lines, l => l.EndsWith($"{job.Title} on {TestComputer.Hall}: Handed over to the printer"));
    }

    [Fact]
    public void Configuration_PrefersTheEnvironmentAndNamesErrors()
    {
        var folder = Directory.CreateTempSubdirectory("amhitz-config-");
        try
        {
            Assert.Null(Configuration.Load(folder.FullName).Server);
            var file = Path.Combine(folder.FullName, Configuration.FileName);
            File.WriteAllText(file, """{ "server": "app.example.com", "appName": "Example", "allowHttp": true } // comment""");
            var options = Configuration.Load(folder.FullName);
            Assert.Equal(("https://app.example.com/", "Example", true), (options.Server!.ToString(), options.AppName, options.AllowHttp));

            options = TerminalClient.ApplyEnvironment(options, name => name == TerminalClient.ServerVariable ? "https://other.example.com" : null);
            Assert.Equal("https://other.example.com/", options.Server!.ToString());
            Assert.Throws<FormatException>(() => TerminalClient.ApplyEnvironment(options, name => name == TerminalClient.ServerVariable ? "ftp://x" : null));
            File.WriteAllText(file, "{");
            Assert.Contains(file, Assert.Throws<FormatException>(() => Configuration.Load(folder.FullName)).Message);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static TestConsole NewConsole() => new TestConsole().Interactive().Size(new Size(140, 40));
}
