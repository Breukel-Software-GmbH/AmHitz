using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AmHitz.Client;
using AmHitz.Shell;
using AmHitz.Shell.Internal;
using AmHitz.Shell.Mac;
using AmHitz.Shell.Mac.Native;
using AmHitz.Shell.Mac.Printing;
using AmHitz.Shell.Printing;
using static AmHitz.Shell.Mac.Native.Cocoa;

namespace AmHitz.Tests;

/// <summary>
/// Limits of the window in a real WKWebView: one web server belongs to the application, another one is foreign. The
/// windows appear on the screen for a moment. Somebody has to be signed in at the Mac.
/// </summary>
public sealed class MacShellTests : IAsyncLifetime
{
    /// <summary>Folder for pictures of the windows. Without it none are created.</summary>
    private const string PicturesVariable = "AMHITZ_TEST_PICTURES";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"amhitz-shell-{Guid.NewGuid():N}");
    private TestPages _own = null!;
    private TestPages _foreign = null!;

    public MacShellTests() => Assert.SkipUnless(OperatingSystem.IsMacOS(), "Only on a Mac.");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string DownloadFolder => Path.Combine(_folder, "Downloads");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(DownloadFolder);
        _own = await TestPages.StartAsync();
        _foreign = await TestPages.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _own.DisposeAsync();
        await _foreign.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public Task MainDocument_ReachesTheBridge() => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        Assert.Equal("true", await JsAsync(window.Web, "send()"));
        await WaitAsync(window.Web, "answers.length === 1");
        Assert.Equal("true", await JsAsync(window.Web, "answers[0].ok && answers[0].data.version === 1"));

        await JsAsync(window.Web, "void amhitz.connect([1]).then(s => window.shell = s)");
        await WaitAsync(window.Web, "window.shell");
        Assert.Equal("\"Example\"", await JsAsync(window.Web, "shell.app.name"));
        await JsAsync(window.Web, "void amhitz.invoke('unknown').catch(e => window.code = e.code)");
        await WaitAsync(window.Web, "window.code === 'unknownMethod'");
        await JsAsync(window.Web, "void amhitz.connect([2]).catch(e => window.code = e.code)");
        await WaitAsync(window.Web, "window.code === 'versionUnsupported'");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Frame_DoesNotReachTheBridge(bool foreign) => InWindowAsync(async window =>
    {
        var target = (foreign ? _foreign : _own).Address + "inside";
        await window.OpenAsync(_own.Address + "frame?target=" + Uri.EscapeDataString(target));

        // The inner page sends its message while loading and then reports what it has received.
        await WaitAsync(window.Web, "fromFrame.length === 1");
        Assert.Equal("[{\"answers\":0,\"amhitz\":false}]", await JsAsync(window.Web, "fromFrame"));
        Assert.Equal("[]", await JsAsync(window.Web, "answers"));

        // The same way works from the main document.
        await JsAsync(window.Web, "send()");
        await WaitAsync(window.Web, "answers.length === 1");
    });

    [Theory]
    [InlineData("location.href = '{0}'", false, false)]
    [InlineData("location.href = '{0}'", true, true)]
    [InlineData("location.href = '/redirect?target=' + encodeURIComponent('{0}')", false, false)]
    [InlineData("void window.open('{0}')", false, false)]
    [InlineData("void window.open('{0}')", true, true)]
    [InlineData("location.href = 'x-apple.systempreferences:'", true, false)]
    [InlineData("void window.open('x-apple.systempreferences:')", true, false)]
    [InlineData("location.href = 'file:///etc/hosts'", true, false)]
    public Task ForeignAddress_DoesNotAppearInTheShell(string script, bool byUser, bool inDefaultBrowser) => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        await RunAsync(window.Web, string.Format(script, _foreign.Address), byUser);
        await Task.Delay(500, Ct);

        // Unlike WebView2, WebKit asks before it sends the request.
        Assert.Equal(inDefaultBrowser ? [new Uri(_foreign.Address)] : [], window.DefaultBrowser);
        Assert.Empty(_foreign.Requests);
        Assert.Equal(script.Contains("redirect", StringComparison.Ordinal), _own.Requests.Contains("/redirect"));
        Assert.Empty(window.Others);
        Assert.Equal(_own.Address, window.Web.Address);
        Assert.Equal("\"Test page\"", await JsAsync(window.Web, "document.title"));
    });

    [Fact]
    public Task SecondaryWindow_ShowsTheApplicationWithoutTheBridge() => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);

        // Applications also open windows only after the server has answered, so no longer directly after the click.
        await RunAsync(window.Web, "void window.open('/', '_blank')", byUser: false);
        await WaitAsync(() => window.Others.Any(w => w.Window.Ask("isVisible")));
        var other = Assert.Single(window.Others);
        await WaitAsync(other.Web, "document.readyState === 'complete' && document.title === 'Test page'");
        Assert.Equal("Test page", other.Window.Send("title").Text());
        Assert.Equal("false", await JsAsync(other.Web, "send()"));
        Assert.Equal("false", await JsAsync(other.Web, "'amhitz' in window || !!window.webkit?.messageHandlers?.amhitz"));

        // From there, too, nothing leads to foreign pages.
        await RunAsync(other.Web, $"location.href = '{_foreign.Address}'", byUser: false);
        await Task.Delay(500, Ct);
        Assert.Equal(_own.Address, other.Web.Address);
        Assert.Empty(_foreign.Requests);

        // The main window keeps its bridge.
        await JsAsync(window.Web, "send()");
        await WaitAsync(window.Web, "answers.length === 1");

        // Closing leaves the page as in a browser.
        Assert.DoesNotContain("/left", _own.Requests);
        other.Window.Send("performClose:", 0);
        await WaitAsync(() => _own.Requests.Contains("/left") && window.Others.Count == 0);
    });

    [Fact]
    public Task BlankWindow_AppearsAtOnceAndCanBeFilledByThePage() => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        await JsAsync(window.Web, "void (window.other = window.open('', '', 'height=300,width=400'))");
        var other = Assert.Single(window.Others);
        Assert.True(other.Window.Ask("isVisible"));
        Assert.Equal((400, 300), (other.Web.View.GetArea("frame").Width, other.Web.View.GetArea("frame").Height));

        await JsAsync(window.Web, "void window.other.document.write('<title>Filled</title><h1>Filled</h1>')");
        await WaitAsync(() => other.Window.Send("title").Text() == "Filled");
        Assert.Equal("false", await JsAsync(other.Web, "'amhitz' in window || !!window.webkit?.messageHandlers?.amhitz"));
        Assert.Equal("false", await JsAsync(other.Web, "window.print.toString().includes('native code')"));
        await JsAsync(window.Web, "void window.other.close()");
        await WaitAsync(() => window.Others.Count == 0);
    });

    [Theory]
    [InlineData("void window.open('/file?pause=1500', '_blank')", true)]
    [InlineData("void window.open('/file', '_blank')", true)]
    [InlineData("location.href = '/file'", false)]
    [InlineData("save()", false)]
    public Task Download_ReceivesTheFileAndOpensNoEmptyWindow(string script, bool newWindow) => InWindowAsync(async window =>
    {
        await File.WriteAllTextAsync(Path.Combine(DownloadFolder, "report.txt"), "already there", Ct);
        await window.OpenAsync(_own.Address);
        await RunAsync(window.Web, script, byUser: false);

        await WaitAsync(() => window.Downloaded.Count == 1);
        var file = Path.Combine(DownloadFolder, "report-2.txt");
        Assert.Equal(file, window.Downloaded.Single());
        Assert.Equal(200_000, new FileInfo(file).Length);
        Assert.Equal("already there", await File.ReadAllTextAsync(Path.Combine(DownloadFolder, "report.txt"), Ct));

        Assert.Equal(newWindow ? 1 : 0, window.Opened);
        Assert.False(window.HasShownAnother);
        await WaitAsync(() => window.Others.Count == 0);
        Assert.Equal("\"Test page\"", await JsAsync(window.Web, "document.title"));
    });

    [Theory]
    [InlineData("confirm('Discard?')", "OK", "true")]
    [InlineData("confirm('Discard?')", "Cancel", "false")]
    [InlineData("prompt('Name?', 'Ada')", "OK", "\"Ada\"")]
    [InlineData("prompt('Name?', 'Ada')", "Cancel", "null")]
    public Task QuestionOfThePage_GetsTheAnswerOfTheUser(string question, string button, string answer) => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        await JsAsync(window.Web, $"void setTimeout(() => window.answer = {question}, 0)");
        await ClickAsync(window.Window, button);
        await WaitAsync(window.Web, "'answer' in window");
        Assert.Equal(answer, await JsAsync(window.Web, "window.answer"));
    });

    [Fact]
    public Task FileSelection_AppearsAtTheWindowAndCanBeCancelled() => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        await JsAsync(window.Web, """
            void (() => {
                const field = document.createElement('input');
                field.type = 'file';
                field.addEventListener('cancel', () => window.cancelled = true);
                document.body.append(field);
                field.click();
            })()
            """);
        await WaitAsync(() => window.Window.Send("attachedSheet") != 0);
        window.Window.Send("attachedSheet").Send("cancel:", 0);
        await WaitAsync(window.Web, "window.cancelled");
    });

    /// <summary>Writes a file; no printer is involved.</summary>
    [Fact]
    public Task Page_CanBePrinted() => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        await JsAsync(window.Web, "void (document.body.innerHTML = '<h1>Printed page</h1>')");
        var file = Path.Combine(_folder, "page.pdf");
        Assert.True(await window.Web.PrintAsync(file));

        using var text = Process.Start(new ProcessStartInfo("/usr/bin/mdimport", ["-t", "-d2", file]) { RedirectStandardError = true, RedirectStandardOutput = true })!;
        var output = await text.StandardError.ReadToEndAsync(Ct) + await text.StandardOutput.ReadToEndAsync(Ct);
        Assert.Contains("kMDItemNumberOfPages = 1", output);
        Assert.True(new FileInfo(file).Length > 3000, output);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PagePrinting_CanBeSwitchedOff(bool allowed) => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        await JsAsync(window.Web, "void window.print()");
        if (allowed)
        {
            // The print panel is a sheet of the window.
            await WaitAsync(() => window.Window.Send("attachedSheet") != 0);
            window.Window.Send("endSheet:returnCode:", window.Window.Send("attachedSheet"), 0);
            await WaitAsync(() => window.Window.Send("attachedSheet") == 0);
        }
        else
        {
            await Task.Delay(1000, Ct);
            Assert.Equal(0, window.Window.Send("attachedSheet"));
        }
    }, allowed);

    [Fact]
    public Task CrashOfThePage_LoadsItAgain() => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        _own.Requests.Clear();
        using (var page = Process.GetProcessById((int)window.Web.View.Send("_webProcessIdentifier")))
            page.Kill();
        await WaitAsync(() => _own.Requests.Contains("/executed"));
        await JsAsync(window.Web, "send()");
        await WaitAsync(window.Web, "answers.length === 1");
    });

    [Fact]
    public Task Pairing_NeedsAClickInTheProgram() => InMainWindowAsync(async (window, _) =>
    {
        await WaitAsync(window.Web!, "document.title === 'Test page'");
        await JsAsync(window.Web!, "void amhitz.connect([1]).then(() => amhitz.invoke('printing.pair', { code: 'ABCD-1234' })).catch(e => window.code = e.code)");

        // Enter does not agree: the question could appear while the user is typing.
        await WaitAsync(() => window.Window.Send("attachedSheet") != 0);
        var sheet = window.Window.Send("attachedSheet");
        Assert.Equal("", Button(sheet.Send("contentView"), "Pair").Send("keyEquivalent").Text());
        await TakePictureAsync(sheet, "question");
        Assert.Equal("false", await JsAsync(window.Web!, "'code' in window"));

        await ClickAsync(window.Window, "Cancel");
        await WaitAsync(window.Web!, "window.code === 'declined'");
    });

    [Fact]
    public Task PrintWindow_SharesAPrinterAndThePageLearnsIt() => InMainWindowAsync(async (window, module) =>
    {
        await WaitAsync(window.Web!, "document.title === 'Test page'");
        await JsAsync(window.Web!, "void (amhitz.on('printing.changed', () => changes++), amhitz.connect([1]).then(s => window.shell = s))");
        await WaitAsync(window.Web!, "window.shell?.capabilities.includes('printing.pair')");

        module.ShowWindow();
        var print = Windows().Single(w => w.Send("title").Text() == "Example – Printing" && w.Ask("isVisible"));
        await WaitAsync(() => All(print.Send("contentView"), "NSPopUpButton").Count == 2);
        var choice = All(print.Send("contentView"), "NSPopUpButton").Single(a => a.Send("accessibilityLabel").Text() == "Sharing of Hall");
        choice.Send("selectItemAtIndex:", 2);
        choice.Send("sendAction:to:", choice.Send("action"), choice.Send("target"));
        Assert.Equal(PrinterSharing.Group, module.Client.GetPrinters().Single(p => p.Name == "Hall").Sharing);
        Assert.Equal(PrinterSharing.None, module.Client.GetPrinters().Single(p => p.Name == "Office").Sharing);

        await WaitAsync(window.Web!, "changes === 1");
        await TakePictureAsync(print, "printing");
        await TakePictureAsync(window.Window, "main");

        // Without a pairing the shared printer is no reason to keep running.
        Assert.False(window.KeepsRunning);
        print.Send("close");
    });

    [Fact]
    public Task MainWindow_ComesBackAfterAFailureAndLeavesThePageAtTheEnd() => InMainWindowAsync(async (window, _) =>
    {
        await WaitAsync(() => window.Window.Send("title").Text() == "Test page");
        Assert.Null(window.Reason);
        Assert.Equal("Printing: Not paired", window.Status);

        await _own.StopAsync();
        window.Web!.View.Send("reload");
        await WaitAsync(() => window.Reason is not null);
        Assert.StartsWith("The server cannot be reached.", window.Reason);
        Assert.Equal("Example", window.Window.Send("title").Text());
        await TakePictureAsync(window.Window, "unreachable");

        await _own.RestartAsync();
        await WaitAsync(() => window.Reason is null && window.Window.Send("title").Text() == "Test page");
        Assert.Equal(window.Web.View, window.Window.Send("firstResponder"));

        _own.Requests.Clear();
        await window.CloseAsync();
        await WaitAsync(() => _own.Requests.Contains("/left"));
    });

    [Fact]
    public async Task UnknownCertificate_CannotBeSkipped()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var own = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(own.Export(X509ContentType.Pfx), null);
        await using var pages = await TestPages.StartAsync(certificate);
        await InMainWindowAsync(async (window, _) =>
        {
            await WaitAsync(() => window.Reason is not null);
            Assert.StartsWith("The certificate of the server is not accepted", window.Reason);
            Assert.Empty(pages.Requests);
        }, pages.Address);
    }

    /// <summary>
    /// The menu is created again when the modules are known. The new one is complete, and former ones do not pile up.
    /// macOS 15 itself may hold on to a single one.
    /// </summary>
    [Fact]
    public Task Menu_IsReplacedWithoutLeavingFormerOnesBehind() => OnMainThreadAsync(async () =>
    {
        var application = new Application(CreateOptions(), []);
        // The table does not keep its content alive.
        var menus = Class("NSHashTable").Send("weakObjectsHashTable").Send("retain");
        var items = Class("NSHashTable").Send("weakObjectsHashTable").Send("retain");
        nint itemsPerMenu = 0;
        for (var i = 0; i < 5; i++)
        {
            InPool(() =>
            {
                application.CreateMenu();
                menus.Send("addObject:", App.Send("mainMenu"));
                var all = MenuItems(App.Send("mainMenu"));
                all.ForEach(item => items.Send("addObject:", item));
                itemsPerMenu = all.Count;
            });
            await Task.Delay(100, Ct);
        }

        InPool(() =>
        {
            // The current one and at most one former one.
            Assert.InRange(menus.Send("allObjects").Send("count"), 1, 2);
            Assert.InRange(items.Send("allObjects").Send("count"), itemsPerMenu, 2 * itemsPerMenu);
        });
        menus.Send("release");
        items.Send("release");

        var titles = MenuItems(App.Send("mainMenu")).Select(i => i.Send("title").Text()).ToList();
        Assert.Contains(ShellText.Get("Menu_Quit", "Example"), titles);
        Assert.Contains(ShellText.Get("Menu_Paste"), titles);
        Assert.Contains(ShellText.Get("Menu_Minimize"), titles);
    });

    /// <summary>Without events macOS may keep for a long time what it releases on its own; here it is gone at the end.</summary>
    private static void InPool(Action work)
    {
        var pool = New("NSAutoreleasePool");
        try
        {
            work();
        }
        finally
        {
            pool.Send("drain");
        }
    }

    private static List<nint> MenuItems(nint menu)
    {
        List<nint> found = [];
        for (nint i = 0; i < menu.Send("numberOfItems"); i++)
        {
            var item = menu.Send("itemAtIndex:", i);
            found.Add(item);
            if (item.Send("submenu") is not 0 and var submenu)
                found.AddRange(MenuItems(submenu));
        }

        return found;
    }

    private static IEnumerable<nint> Windows()
    {
        var windows = App.Send("windows");
        for (nint i = 0; i < windows.Send("count"); i++)
            yield return windows.Send("objectAtIndex:", i);
    }

    private ShellOptions CreateOptions(bool allowPrinting = true)
        => new ShellOptions { AppId = "amhitz.test", AppName = "Example", AppVersion = "2.0.0", DataDirectory = _folder, AllowPagePrinting = allowPrinting }.Validate();

    private Task InWindowAsync(Func<TestWindow, Task> check, bool allowPrinting = true) => OnMainThreadAsync(async () =>
    {
        await using var window = new TestWindow(new OriginBoundary(new Uri(_own.Address)), CreateOptions(allowPrinting), DownloadFolder);
        await check(window);
    });

    private Task InMainWindowAsync(Func<MainWindow, PrintModule, Task> check, string? server = null) => OnMainThreadAsync(async () =>
    {
        var store = new ShellStore(_folder);
        store.Save(new ShellSettings(new Uri(server ?? _own.Address), new WindowBounds(100, 100, 900, 700, false)));
        var module = new PrintModule(o => new PrintClient(o, new NoPrinter(), new NoProtection()), m => new PrintWindow(m));
        var window = new MainWindow(CreateOptions(), store, [module], webStore: null, DownloadFolder);
        window.ShowWindow();
        try
        {
            await window.StartAsync();
            await check(window, module);
        }
        finally
        {
            await window.CloseAsync();
            window.Window.Send("close");
        }
    });

    private static Task OnMainThreadAsync(Func<Task> course)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MainThread.Post(async () =>
        {
            // Continuations have to return to the main thread, also after waiting for the test server.
            SynchronizationContext.SetSynchronizationContext(new MainThread());
            try
            {
                await course();
                result.SetResult();
            }
            catch (Exception ex)
            {
                result.SetException(ex);
            }
        });
        return result.Task;
    }

    /// <summary>Runs a script as after a click and returns its result as JSON.</summary>
    private static async Task<string> JsAsync(WebView web, string script)
    {
        var (value, error) = await Callback.WaitAsync(
            block => web.View.Send("evaluateJavaScript:completionHandler:", String($"JSON.stringify({script}) ?? ''"), block),
            (value, error) => (value.Text(), error == 0 ? null : error.Send("description").Text()));
        Assert.Null(error);
        return value;
    }

    /// <param name="byUser">
    /// WebKit takes scripts of the program for actions of the user and passes that on to timers for up to a second.
    /// </param>
    private static async Task RunAsync(WebView web, string script, bool byUser)
    {
        await JsAsync(web, $"void setTimeout(() => {{ window.executed = true; {script}; }}, {(byUser ? 0 : 1200)})");
        await WaitAsync(web, "window.executed");
    }

    private static async Task WaitAsync(WebView web, string condition)
    {
        for (var i = 0; await JsAsync(web, $"!!({condition})") != "true"; i++)
        {
            Assert.True(i < 200, $"Did not become true: {condition}");
            await Task.Delay(50, Ct);
        }
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 200, "The condition did not become true.");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>Clicks a button of the dialog attached to the window.</summary>
    private static async Task ClickAsync(nint window, string title)
    {
        await WaitAsync(() => window.Send("attachedSheet") != 0);
        Button(window.Send("attachedSheet").Send("contentView"), title).Send("performClick:", 0);
        await WaitAsync(() => window.Send("attachedSheet") == 0);
    }

    private static nint Button(nint view, string title) => All(view, "NSButton").Single(b => b.Send("title").Text() == title);

    private static List<nint> All(nint view, string type)
    {
        List<nint> found = view.Ask("isKindOfClass:", Class(type)) ? [view] : [];
        var children = view.Send("subviews");
        for (nint i = 0; i < children.Send("count"); i++)
            found.AddRange(All(children.Send("objectAtIndex:", i), type));
        return found;
    }

    /// <summary>Draws the controls of a window into a file. The web page itself stays blank there.</summary>
    private static async Task TakePictureAsync(nint window, string name)
    {
        if (Environment.GetEnvironmentVariable(PicturesVariable) is not { Length: > 0 } folder)
            return;

        await Task.Delay(700, Ct);
        const int Png = 4;
        var frame = window.Send("contentView").Send("superview");
        var area = frame.GetArea("bounds");
        var picture = frame.Send("bitmapImageRepForCachingDisplayInRect:", area);
        ObjectiveC.Send(frame, ObjectiveC.Selector("cacheDisplayInRect:toBitmapImageRep:"), area, picture);
        picture.Send("representationUsingType:properties:", Png, Class("NSDictionary").Send("dictionary"))
            .Send("writeToFile:atomically:", String(Path.Combine(folder, name + ".png")), 1);
    }

    private sealed class TestWindow : IWebHost, IAsyncDisposable
    {
        private readonly OriginBoundary _boundary;
        private readonly ShellOptions _options;
        private readonly Downloads _downloads;

        public TestWindow(OriginBoundary boundary, ShellOptions options, string downloads)
        {
            _boundary = boundary;
            _options = options;
            _downloads = new Downloads(downloads, Downloaded.Add);
            var configuration = WebView.CreateConfiguration(store: null);
            Web = new WebView(boundary, this, options, configuration, new Bridge(boundary, options, []));
            configuration.Send("release");
            Window = Controls.CreateWindow("Test", 600, 400, 200, 150);
            Window.Send("setContentView:", Web.View);
            Window.Send("orderFront:", 0);
        }

        public nint Window { get; }

        public WebView Web { get; }

        public List<Uri> DefaultBrowser { get; } = [];

        public List<SecondaryWindow> Others { get; } = [];

        public List<string?> Downloaded { get; } = [];

        public int Opened { get; private set; }

        public bool HasShownAnother { get; private set; }

        public async Task OpenAsync(string address)
        {
            Web.Open(address);
            await WaitAsync(Web, "document.readyState === 'complete' && document.title === 'Test page'");
        }

        public void OpenInDefaultBrowser(Uri address) => DefaultBrowser.Add(address);

        public nint CreateWindow(nint configuration, nint features, bool immediately)
        {
            var window = new SecondaryWindow(configuration, features, immediately, _boundary, this, _options, w => Others.Remove(w));
            window.Web.ContentShown += () => HasShownAnother = true;
            Others.Add(window);
            Opened++;
            return window.Web.View;
        }

        public void TakeDownload(nint download) => _downloads.Take(download);

        public async ValueTask DisposeAsync()
        {
            foreach (var open in Others.ToList())
                await open.CloseAsync();
            Window.Send("setContentView:", 0);
            Web.Dispose();
            Window.Send("close");
            Window.Send("release");
        }
    }

    private sealed class NoPrinter : IPrintOutput
    {
        public IReadOnlyList<string> GetPrinters() => ["Hall", "Office"];

        public void Print(string printer, string title, byte[] pdf) => throw new NotSupportedException();
    }

    private sealed class NoProtection : ITokenProtector
    {
        public string Protect(string token) => token;

        public string Unprotect(string value) => value;
    }
}
