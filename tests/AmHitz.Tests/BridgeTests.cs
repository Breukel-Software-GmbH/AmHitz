using System.Text.Json;
using AmHitz.Client;
using AmHitz.Shell;
using AmHitz.Shell.Internal;
using AmHitz.Shell.Printing;

namespace AmHitz.Tests;

/// <summary>Bridge contract without a browser: protocol, versions, format, states and pairing against the real server.</summary>
public sealed class BridgeTests : IAsyncLifetime
{
    private const string Page = "http://localhost/settings";
    private const string Hello = """{"id":"1","method":"hello","data":{"versions":[1]}}""";
    private const string Status = """{"id":"2","method":"printing.status"}""";

    private readonly TestApp _app = new();
    private readonly TestView _view = new();
    private TestComputer _computer = null!;
    private ShellSession _session = null!;
    private PrintModule _module = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Bridge Bridge => _session.Bridge;

    public async ValueTask InitializeAsync()
    {
        _computer = new TestComputer(_app);
        await StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _session.DisposeAsync();
        _computer.Dispose();
        _app.Dispose();
    }

    [Fact]
    public async Task Course_ConnectsPairsAndShares()
    {
        var shell = await AskAsync(Hello);
        Assert.Equal((1, "Example", "2.0.0", Environment.MachineName), (
            shell.GetProperty("version").GetInt32(), shell.GetProperty("app").GetProperty("name").GetString(),
            shell.GetProperty("app").GetProperty("version").GetString(), shell.GetProperty("deviceName").GetString()));
        Assert.Equal(["printing.status", "printing.setSharing", "printing.pair"], shell.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(JsonValueKind.Null, (await AskAsync(Status)).GetProperty("deviceId").ValueKind);

        var user = await _computer.World.NewUserAsync();
        var paired = await AskAsync(Pair(await _computer.World.PairingCodeAsync(user)));
        Assert.Equal(_computer.DeviceId, paired.GetProperty("deviceId").GetGuid());
        Assert.Contains("http://localhost/", Assert.Single(_view.Questions));
        Assert.False(_session.KeepsRunning);

        var shared = await AskAsync(Share(TestComputer.Hall, "group"));
        Assert.Equal([(TestComputer.Hall, "group"), (TestComputer.Office, "none"), ("Storage", "none")], shared.GetProperty("printers").EnumerateArray()
            .Select(p => (p.GetProperty("name").GetString()!, p.GetProperty("sharing").GetString()!)));
        Assert.True(_session.KeepsRunning);
        await TestComputer.WaitAsync(() => _session.Status == "Printing: Connected, 1 printer shared");
    }

    [Theory]
    [InlineData("https://localhost/")]
    [InlineData("http://localhost:8080/")]
    [InlineData("http://localhost.example.com/")]
    [InlineData("about:blank")]
    [InlineData("")]
    [InlineData(null)]
    public async Task ForeignSender_GetsNoAnswerAndChangesNothing(string? sender)
    {
        await AskAsync(Hello);
        foreach (var message in new[] { Hello, Status, Share("Storage", "group"), Pair("ABCD-2345") })
            Assert.Null(await Bridge.ProcessAsync(sender, message));

        Assert.Empty(_view.Questions);
        Assert.All(_computer.Client.GetPrinters(), p => Assert.Equal(PrinterSharing.None, p.Sharing));
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"hello\"")]
    [InlineData("""{"method":"hello","data":{"versions":[1]}}""")]
    [InlineData("""{"id":1,"method":"hello","data":{"versions":[1]}}""")]
    [InlineData("""{"id":"","method":"hello","data":{"versions":[1]}}""")]
    [InlineData("""{"id":null,"method":"hello","data":{"versions":[1]}}""")]
    [InlineData("""{"id":"1","data":{"versions":[1]}}""")]
    [InlineData("""{"id":"1","id":"2","method":"hello","data":{"versions":[1]}}""")]
    [InlineData("""{"id":"1","method":"hello","data":{"versions":[1],"versions":[1]}}""")]
    [InlineData("""{"ID":"1","METHOD":"hello","data":{"versions":[1]}}""")]
    public async Task UnreadableMessage_IsDropped(string message) => Assert.Null(await Bridge.ProcessAsync(Page, message));

    [Fact]
    public async Task TooLongMessageOrId_IsDropped()
    {
        Assert.Null(await Bridge.ProcessAsync(Page, Hello.Replace("\"1\"", $"\"{new string('x', 65)}\"")));
        Assert.Null(await Bridge.ProcessAsync(Page, Hello.PadRight(BridgeContract.MaxMessageLength + 1)));
        Assert.NotNull(await Bridge.ProcessAsync(Page, Hello.PadRight(BridgeContract.MaxMessageLength)));
    }

    [Theory]
    [InlineData("""{"id":"1","method":"hello"}""")]
    [InlineData("""{"id":"1","method":"hello","data":{"versions":null}}""")]
    [InlineData("""{"id":"1","method":"hello","data":{"versions":["1"]}}""")]
    [InlineData("""{"id":"1","method":"hello","data":[1]}""")]
    [InlineData("""{"id":"1","method":"printing.setSharing"}""")]
    [InlineData("""{"id":"1","method":"printing.setSharing","data":{"printer":"Hall"}}""")]
    [InlineData("""{"id":"1","method":"printing.setSharing","data":{"printer":null,"sharing":"owner"}}""")]
    [InlineData("""{"id":"1","method":"printing.setSharing","data":{"printer":"Hall","sharing":"all"}}""")]
    [InlineData("""{"id":"1","method":"printing.setSharing","data":{"printer":"Hall","sharing":1}}""")]
    [InlineData("""{"id":"1","method":"printing.setSharing","data":{"printer":"Unknown","sharing":"owner"}}""")]
    [InlineData("""{"id":"1","method":"printing.pair"}""")]
    [InlineData("""{"id":"1","method":"printing.pair","data":{"code":""}}""")]
    [InlineData("""{"id":"1","method":"printing.pair","data":{"code":"ABCD-2345-ABCD-2345-A"}}""")]
    [InlineData("""{"id":"1","method":"printing.pair","data":{"code":12345678}}""")]
    public async Task InvalidData_IsRefused(string message)
    {
        await AskAsync(Hello);

        Assert.Equal(BridgeError.Invalid, await ErrorAsync(message));

        Assert.Empty(_view.Questions);
        Assert.Empty(_computer.Connection.Requests);
        Assert.All(_computer.Client.GetPrinters(), p => Assert.Equal(PrinterSharing.None, p.Sharing));
    }

    [Fact]
    public async Task Version_IsNegotiatedBeforeAnythingElse()
    {
        Assert.Equal(BridgeError.NotConnected, await ErrorAsync(Status));

        Assert.Equal(BridgeError.VersionUnsupported, await ErrorAsync(Hello.Replace("[1]", "[2,3]")));
        Assert.Equal(BridgeError.NotConnected, await ErrorAsync(Status));

        // A newer page offers both versions; additional fields do not matter.
        var shell = await AskAsync("""{"id":"1","method":"hello","new":true,"data":{"versions":[2,1],"new":{}}}""");
        Assert.Equal(1, shell.GetProperty("version").GetInt32());
        Assert.Equal(BridgeError.UnknownMethod, await ErrorAsync("""{"id":"3","method":"printing.readToken"}"""));

        Bridge.StartDocument();
        Assert.Equal(BridgeError.NotConnected, await ErrorAsync(Status));
    }

    [Fact]
    public async Task DeclinedQuestion_DoesNotPair()
    {
        _view.Confirm = () => Task.FromResult(false);
        await AskAsync(Hello);

        Assert.Equal(BridgeError.Declined, await ErrorAsync(Pair("ABCD-2345")));

        Assert.Empty(_computer.Connection.Requests);
        Assert.Null(_computer.Client.Pairing);
    }

    [Theory]
    [InlineData("none", "owner")]
    [InlineData("none", "group")]
    [InlineData("owner", "group")]
    public async Task ExtendingSharing_AsksBeforeChanging(string from, string to)
    {
        await AskAsync(Hello);
        _computer.Client.SetSharing(TestComputer.Hall, ParseSharing(from));
        _view.Questions.Clear();

        var shared = await AskAsync(Share(TestComputer.Hall, to));

        Assert.Equal(ParseSharing(to), CurrentSharing(TestComputer.Hall));
        Assert.Equal(to, shared.GetProperty("printers").EnumerateArray()
            .Single(p => p.GetProperty("name").GetString() == TestComputer.Hall).GetProperty("sharing").GetString());
        var question = Assert.Single(_view.Questions);
        Assert.Contains(TestComputer.Hall, question);
        Assert.Contains("Example", question);
    }

    [Theory]
    [InlineData("none", "owner")]
    [InlineData("none", "group")]
    [InlineData("owner", "group")]
    public async Task DeclinedSharingExpansion_ChangesNothing(string from, string to)
    {
        await AskAsync(Hello);
        _computer.Client.SetSharing(TestComputer.Hall, ParseSharing(from));
        _view.Questions.Clear();
        _view.Confirm = () => Task.FromResult(false);

        Assert.Equal(BridgeError.Declined, await ErrorAsync(Share(TestComputer.Hall, to)));

        Assert.Equal(ParseSharing(from), CurrentSharing(TestComputer.Hall));
        Assert.Single(_view.Questions);
    }

    [Theory]
    [InlineData("owner", "none")]
    [InlineData("group", "none")]
    [InlineData("group", "owner")]
    [InlineData("none", "none")]
    [InlineData("owner", "owner")]
    [InlineData("group", "group")]
    public async Task ReducingOrKeepingSharing_DoesNotAsk(string from, string to)
    {
        await AskAsync(Hello);
        _computer.Client.SetSharing(TestComputer.Hall, ParseSharing(from));
        _view.Questions.Clear();

        await AskAsync(Share(TestComputer.Hall, to));

        Assert.Empty(_view.Questions);
        Assert.Equal(ParseSharing(to), CurrentSharing(TestComputer.Hall));
    }

    [Fact]
    public async Task SecondOpenQuestion_IsBusy()
    {
        await AskAsync(Hello);
        var question = new TaskCompletionSource<bool>();
        _view.Confirm = () => question.Task;
        var first = Bridge.ProcessAsync(Page, Share(TestComputer.Hall, "owner"));

        Assert.Equal(BridgeError.Busy, await ErrorAsync(Share(TestComputer.Office, "group")));
        Assert.Equal(BridgeError.Busy, await ErrorAsync(Pair("ABCD-2345")));

        question.SetResult(false);
        var answer = JsonElement.Parse((await first.WaitAsync(TimeSpan.FromSeconds(5), Ct))!);
        Assert.Equal(BridgeError.Declined, answer.GetProperty("error").GetProperty("code").GetString());
        Assert.All(_computer.Client.GetPrinters(), p => Assert.Equal(PrinterSharing.None, p.Sharing));

        _view.Confirm = () => Task.FromResult(true);
        await AskAsync(Share(TestComputer.Hall, "owner"));
        Assert.Equal(PrinterSharing.Owner, CurrentSharing(TestComputer.Hall));
    }

    [Fact]
    public async Task PageLeftDuringSharingQuestion_ChangesNothingAndAnswersNothing()
    {
        await AskAsync(Hello);
        var question = new TaskCompletionSource<bool>();
        _view.Confirm = () => question.Task;
        var change = Bridge.ProcessAsync(Page, Share(TestComputer.Hall, "group"));

        Bridge.StartDocument();
        question.SetResult(true);

        Assert.Null(await change.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.All(_computer.Client.GetPrinters(), p => Assert.Equal(PrinterSharing.None, p.Sharing));

        await AskAsync(Hello);
        _view.Confirm = () => Task.FromResult(false);
        Assert.Equal(BridgeError.Declined, await ErrorAsync(Share(TestComputer.Hall, "group")));
    }

    [Fact]
    public async Task PrintWindowSetSharing_DoesNotAsk()
    {
        _view.Confirm = () => throw new InvalidOperationException("The print window must not ask.");
        await _module.SetSharingAsync(_view, TestComputer.Hall, PrinterSharing.Group);

        Assert.Equal(PrinterSharing.Group, CurrentSharing(TestComputer.Hall));
        Assert.Empty(_view.Questions);
    }

    [Fact]
    public async Task PageLeftDuringTheQuestion_NeitherPairsNorAnswers()
    {
        var question = new TaskCompletionSource<bool>();
        _view.Confirm = () => question.Task;
        await AskAsync(Hello);
        var pairing = Bridge.ProcessAsync(Page, Pair("ABCD-2345"));
        Assert.Equal(BridgeError.Busy, await ErrorAsync(Pair("ABCD-2345")));

        Bridge.StartDocument();
        question.SetResult(true);

        Assert.Null(await pairing.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Empty(_computer.Connection.Requests);

        // The next page can pair again.
        _view.Confirm = () => Task.FromResult(false);
        await AskAsync(Hello);
        Assert.Equal(BridgeError.Declined, await ErrorAsync(Pair("ABCD-2345")));
    }

    [Fact]
    public async Task Failure_NamesNeitherCodeNorToken()
    {
        var answers = new List<string?> { await Bridge.ProcessAsync(Page, Hello) };
        var user = await _computer.World.NewUserAsync();
        await AskAsync(Pair(await _computer.World.PairingCodeAsync(user)));
        await TestComputer.WaitAsync(() => _computer.Connection.Requests.Any(r => r.Token is not null));
        var token = _computer.Connection.Requests.Last(r => r.Token is not null).Token!;
        foreach (var message in new[] { Status, Share("Storage", "group"), Pair("ABCD-2345") })
            answers.Add(await Bridge.ProcessAsync(Page, message));

        Assert.EndsWith("""{"code":"failed"}}""", answers[^1]);
        lock (_view.Sent)
            answers.AddRange(_view.Sent);
        Assert.All(answers, a =>
        {
            Assert.DoesNotContain(token, a);
            Assert.DoesNotContain("ABCD", a);
        });
    }

    [Fact]
    public async Task SharingThatCannotBeStored_IsReported()
    {
        await AskAsync(Hello);
        using (File.Open(Path.Combine(_computer.Folder, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(BridgeError.Failed, await ErrorAsync(Share("Storage", "group")));

        await AskAsync(Share("Storage", "group"));
        Assert.Equal(PrinterSharing.Group, _computer.Client.GetPrinters()[0].Sharing);
    }

    [Fact]
    public async Task PairingThatCannotBeStoredOrRemoved_IsExplained()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "An open file blocks its replacement only on Windows.");
        var settings = Path.Combine(_computer.Folder, "settings.json");
        _view.Inputs.Enqueue(await _computer.World.PairingCodeAsync(await _computer.World.NewUserAsync()));
        using (File.Open(settings, FileMode.Open, FileAccess.Read, FileShare.None))
            await _module.PairAsync(_view);
        Assert.Contains("The pairing cannot be stored on this computer.", Assert.Single(_view.Messages));
        Assert.Null(_computer.Client.Pairing);

        await _computer.PairAsync();
        using (File.Open(settings, FileMode.Open, FileAccess.Read, FileShare.None))
            await _module.UnpairAsync(_view);
        Assert.StartsWith("The pairing cannot be removed.", _view.Messages[^1]);
        Assert.NotNull(_computer.Client.Pairing);

        await _module.UnpairAsync(_view);
        Assert.Null(_computer.Client.Pairing);
    }

    [Fact]
    public async Task Changes_AreReportedOnceAndOnlyAfterConnecting()
    {
        _computer.Client.SetSharing("Storage", PrinterSharing.Owner);
        Assert.Empty(_view.Sent);
        await AskAsync(Hello);

        _computer.Client.SetSharing(TestComputer.Hall, PrinterSharing.Owner);
        Assert.Equal(["""{"event":"printing.changed"}"""], _view.Sent);
        _computer.Client.SetSharing(TestComputer.Hall, PrinterSharing.Owner);
        Assert.Single(_view.Sent);

        // After the server has refused the token, the computer counts as not paired.
        await _computer.PairAsync();
        await TestComputer.WaitAsync(() => _computer.Client.State.Connection == ConnectionStatus.Connected);
        _computer.Connection.Intervention = (_, response) =>
        {
            response.StatusCode = System.Net.HttpStatusCode.Unauthorized;
            response.Content = new StringContent("""{"code":"deviceTokenInvalid"}""", null, "application/json");
            return Task.CompletedTask;
        };
        _computer.Client.Wake();
        await TestComputer.WaitAsync(() => _computer.Client.State.Connection == ConnectionStatus.NotPaired);
        var status = await AskAsync(Status);
        Assert.Equal((JsonValueKind.Null, "tokenRejected"), (status.GetProperty("deviceId").ValueKind, status.GetProperty("notice").GetString()));
    }

    [Fact]
    public async Task ServerChange_AsksAndRemovesThePairing()
    {
        await _computer.PairAsync();
        var other = new Uri("https://other.example.com/");
        _view.Confirm = () => Task.FromResult(false);
        Assert.False(await _session.ChangeServerAsync(other));
        Assert.NotNull(_computer.Client.Pairing);

        _view.Confirm = () => Task.FromResult(true);
        Assert.True(await _session.ChangeServerAsync(other));
        Assert.Null(_computer.Client.Pairing);
        Assert.Null(await Bridge.ProcessAsync(Page, Hello));
        Assert.NotNull(await Bridge.ProcessAsync("https://other.example.com/", Hello));
        Assert.Equal(other, new ShellStore(_computer.Folder).Settings.Server);
    }

    [Theory]
    [InlineData("http://localhost/settings/", true)]
    [InlineData("http://other.example.com/settings/", false)]
    public async Task Start_KeepsOnlyThePairingOfItsServer(string window, bool kept)
    {
        await _computer.PairAsync();
        var store = new ShellStore(_computer.Folder);
        store.Save(new ShellSettings(new Uri(window)));
        var module = new PrintModule(_ => _computer.Client, _ => throw new NotSupportedException());
        await using var session = new ShellSession(_session.Options, store, [module], _view);
        await session.StartAsync();

        if (kept)
            await TestComputer.WaitAsync(() => _computer.Client.State.Connection == ConnectionStatus.Connected);
        else
            await TestComputer.WaitAsync(() => _computer.Client.Pairing is null);
        Assert.Equal(kept, _computer.Client.Pairing is not null);
    }

    [Fact]
    public async Task Modules_CannotUseNamesOfOthers()
    {
        var modules = new ShellModules(_session.Options);
        Assert.Throws<ArgumentException>(() => modules.Add(new TestModule("scanning", "printing.pair")));
        modules.Add(new TestModule("scanning", "scanning.start"));
        Assert.Throws<ArgumentException>(() => modules.Add(new TestModule("scanning", "scanning.stop")));

        await using var session = new ShellSession(_session.Options, new ShellStore(_computer.Folder), modules.All, _view);
        await session.StartAsync();
        Assert.Throws<ArgumentException>(() => ((TestModule)modules.All[0]).Host!.Raise("printing.changed"));
        await session.Bridge.ProcessAsync(Page, Hello);
        Assert.Equal("""{"id":"1","ok":false,"error":{"code":"failed"}}""",
            await session.Bridge.ProcessAsync(Page, """{"id":"1","method":"scanning.start"}"""));
    }

    private async Task StartAsync()
    {
        var store = new ShellStore(_computer.Folder);
        store.Save(new ShellSettings(TestComputer.Address));
        var options = new ShellOptions { AppId = "amhitz.test", AppName = "Example", AppVersion = "2.0.0", DataDirectory = _computer.Folder }.Validate();
        _module = new PrintModule(_ => _computer.Client, _ => throw new NotSupportedException());
        _session = new ShellSession(options, store, [_module], _view);
        await _session.StartAsync();
    }

    private static string Pair(string code) => $$$"""{"id":"3","method":"printing.pair","data":{"code":"{{{code}}}"}}""";

    private static string Share(string printer, string sharing)
        => $$$"""{"id":"4","method":"printing.setSharing","data":{"printer":"{{{printer}}}","sharing":"{{{sharing}}}"}}""";

    private static PrinterSharing ParseSharing(string sharing) => Enum.Parse<PrinterSharing>(sharing, ignoreCase: true);

    private PrinterSharing CurrentSharing(string printer)
        => _computer.Client.GetPrinters().Single(p => p.Name == printer).Sharing;

    private async Task<JsonElement> AskAsync(string message)
    {
        var answer = await AnswerAsync(message);
        Assert.True(answer.GetProperty("ok").GetBoolean(), answer.GetRawText());
        return answer.GetProperty("data");
    }

    private async Task<string?> ErrorAsync(string message)
    {
        var answer = await AnswerAsync(message);
        Assert.False(answer.GetProperty("ok").GetBoolean(), answer.GetRawText());
        return answer.GetProperty("error").GetProperty("code").GetString();
    }

    private async Task<JsonElement> AnswerAsync(string message)
    {
        var text = await Bridge.ProcessAsync(Page, message);
        Assert.NotNull(text);
        var answer = JsonElement.Parse(text);
        Assert.Equal(JsonElement.Parse(message).GetProperty("id").GetString(), answer.GetProperty("id").GetString());
        return answer;
    }

    private sealed class TestModule(string name, params string[] methods) : IShellModule
    {
        public event Action? StateChanged
        {
            add { }
            remove { }
        }

        public string Name => name;

        public IReadOnlyList<string> Methods => methods;

        public IReadOnlyList<ShellCommand> Commands => [];

        public ShellModuleState State => new();

        public IShellHost? Host { get; private set; }

        public Task StartAsync(IShellHost host, CancellationToken ct)
        {
            Host = host;
            return Task.CompletedTask;
        }

        public Task<object?> InvokeAsync(string method, JsonElement data, CancellationToken ct) => throw new InvalidOperationException("secret");

        public Task<bool> ServerChangingAsync(Uri newServer, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> PrepareExitAsync(CancellationToken ct) => Task.FromResult(true);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
