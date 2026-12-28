using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using AmHitz.Client;

namespace AmHitz.Tests;

/// <summary>
/// A computer with print client and connection to the test server. Data folder and printer survive a crash, everything
/// else is created anew at a restart.
/// </summary>
public sealed class TestComputer : IDisposable
{
    public const string Hall = "Hall";
    public const string Office = "Office";
    public static readonly Uri Address = new("http://localhost/");

    private readonly TestApp _app;

    public TestComputer(TestApp app)
    {
        _app = app;
        World = new TestWorld(app);
        Start();
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public TestWorld World { get; }

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), $"amhitz-client-{Guid.NewGuid():N}");

    public ClientOptions Options => new() { AppId = "amhitz.test", AppName = "Test Client", AppVersion = "1.0.0", DataDirectory = Folder };

    public TestPrinter Printer { get; } = new();

    public TestConnection Connection { get; private set; } = null!;

    public PrintClient Client { get; private set; } = null!;

    public TestUser User { get; private set; } = null!;

    public Guid DeviceId => Client.Pairing!.DeviceId;

    /// <summary>Ends the running client without any cleanup and starts it again.</summary>
    public void Start(ITokenProtector? protector = null, IPrintOutput? output = null, ClientOptions? options = null)
    {
        Client?.Store.Dispose();
        Connection = new TestConnection { InnerHandler = _app.CreateHandler() };
        Client = new PrintClient(options ?? Options, output ?? Printer, protector ?? new TestProtector(), Connection, _app.Time);
    }

    public async Task PairAsync(TestUser? user = null)
    {
        User = user ?? await World.NewUserAsync();
        await Client.PairAsync(await World.PairingCodeAsync(User), Address, ct: Ct);
    }

    /// <summary>Paired, both printers shared with the owner, polled once.</summary>
    public async Task<TestComputer> ReadyAsync()
    {
        await PairAsync();
        Client.SetSharing(Hall, PrinterSharing.Owner);
        Client.SetSharing(Office, PrinterSharing.Owner);
        await StepAsync();
        Assert.Equal(ConnectionStatus.Connected, Client.State.Connection);
        return this;
    }

    public Task<PrintJobInfo> PrintAsync(string printer = Hall) => World.PrintAsync(User, DeviceId, printer);

    public Task<PrintJobInfo> OnServerAsync(PrintJobInfo job) => World.JobAsync(User, job.Id);

    public LocalJob Local(PrintJobInfo job) => Client.Store.FindJob(job.Id)!;

    /// <summary>One poll including all work that follows from it.</summary>
    public async Task<TimeSpan?> StepAsync()
    {
        var interval = await Client.StepAsync(Ct);
        await Client.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(60), Ct);
        return interval;
    }

    public static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 200, "The condition did not become true.");
            await Task.Delay(50, Ct);
        }
    }

    public void Dispose()
    {
        Printer.Release();
        Client.Dispose();
        Directory.Delete(Folder, recursive: true);
    }
}

public sealed class TestPrinter : IPrintOutput
{
    private readonly ManualResetEventSlim _continue = new(true);
    private string? _blocked;

    public List<string> Names { get; } = [TestComputer.Hall, TestComputer.Office, "Storage"];

    public ConcurrentQueue<(string Printer, string Title, byte[] Pdf)> Prints { get; } = new();

    public Exception? Error { get; set; }

    public IReadOnlyList<string> GetPrinters() => Names;

    public void Print(string printer, string title, byte[] pdf)
    {
        if (Error is { } error)
            throw error;

        Prints.Enqueue((printer, title, pdf));
        if (printer == _blocked)
            _continue.Wait();
    }

    /// <summary>The printer accepts the document but does not return.</summary>
    public void Block(string printer)
    {
        _blocked = printer;
        _continue.Reset();
    }

    public void Release()
    {
        _blocked = null;
        _continue.Set();
    }
}

/// <summary>Protection that the user can refuse, like a keychain.</summary>
public sealed class TestProtector : ITokenProtector
{
    public bool Refuses { get; set; }

    public string Protect(string token)
        => Refuses ? throw new CryptographicException("Access denied.") : Convert.ToBase64String([.. token.Select(c => (byte)~c)]);

    public string Unprotect(string value)
        => Refuses ? throw new CryptographicException("Access denied.") : new([.. Convert.FromBase64String(value).Select(b => (char)(byte)~b)]);
}

/// <summary>Connection to the server that can fail or lose answers.</summary>
public sealed class TestConnection : DelegatingHandler
{
    private readonly ConcurrentQueue<(string Path, string? Token)> _requests = new();

    public IReadOnlyList<(string Path, string? Token)> Requests => [.. _requests];

    /// <summary>Requests that do not reach the server.</summary>
    public Predicate<string> IsBroken { get; set; } = _ => false;

    /// <summary>Requests that the server processes but whose answer is lost.</summary>
    public Predicate<string> LosesAnswer { get; set; } = _ => false;

    /// <summary>Answers of somebody else, for example a proxy. The request does not reach the server.</summary>
    public Func<string, HttpResponseMessage?> Replacement { get; set; } = _ => null;

    /// <summary>Changes answers.</summary>
    public Func<string, HttpResponseMessage, Task>? Intervention { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        _requests.Enqueue((path, request.Headers.Authorization?.Parameter));
        if (IsBroken(path))
            throw new HttpRequestException("connection broken");
        if (Replacement(path) is { } replacement)
            return replacement;

        var response = await base.SendAsync(request, cancellationToken);
        if (LosesAnswer(path))
        {
            response.Dispose();
            throw new HttpRequestException("answer lost", null, HttpStatusCode.OK);
        }

        if (Intervention is not null)
            await Intervention(path, response);
        return response;
    }
}
