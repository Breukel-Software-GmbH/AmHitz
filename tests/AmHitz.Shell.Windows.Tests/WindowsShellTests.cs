using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Windows.Forms;
using AmHitz.Client;
using AmHitz.Shell;
using AmHitz.Shell.Internal;
using AmHitz.Shell.Printing;
using AmHitz.Shell.Windows;
using AmHitz.Shell.Windows.Printing;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AmHitz.Tests;

/// <summary>
/// Limits of the window in a real WebView2: one web server belongs to the application, another one is foreign. The
/// windows appear on the screen for a moment.
/// </summary>
public sealed class WindowsShellTests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"amhitz-shell-{Guid.NewGuid():N}");
    private TestPages _own = null!;
    private TestPages _foreign = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _own = await TestPages.StartAsync();
        _foreign = await TestPages.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _own.DisposeAsync();
        await _foreign.DisposeAsync();

        // The browser process ends shortly after its last window and holds its profile until then.
        for (var i = 0; Directory.Exists(_folder); i++)
        {
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 100)
            {
                await Task.Delay(100, CancellationToken.None);
            }
        }
    }

    [Fact]
    public Task MainDocument_ReachesTheBridge() => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        Assert.Equal("true", await window.JsAsync("send()"));
        await window.WaitAsync("answers.length === 1");
        Assert.Equal("true", await window.JsAsync("answers[0].ok && answers[0].data.version === 1"));

        await window.JsAsync("void amhitz.connect([1]).then(s => window.shell = s)");
        await window.WaitAsync("window.shell");
        Assert.Equal("\"Example\"", await window.JsAsync("shell.app.name"));
        await window.JsAsync("void amhitz.invoke('unknown').catch(e => window.code = e.code)");
        await window.WaitAsync("window.code === 'unknownMethod'");
        await window.JsAsync("void amhitz.connect([2]).catch(e => window.code = e.code)");
        await window.WaitAsync("window.code === 'versionUnsupported'");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Frame_DoesNotReachTheBridge(bool foreign) => InWindowAsync(async window =>
    {
        var target = (foreign ? _foreign : _own).Address + "inside";
        await window.OpenAsync(_own.Address + "frame?target=" + Uri.EscapeDataString(target));

        // The inner page sends its message while loading and then reports what it has received.
        await window.WaitAsync("fromFrame.length === 1");
        Assert.Equal("[{\"answers\":0,\"amhitz\":false}]", await window.JsAsync("fromFrame"));
        Assert.Equal("[]", await window.JsAsync("answers"));

        // The same way works from the main document.
        await window.JsAsync("send()");
        await window.WaitAsync("answers.length === 1");
    });

    [Fact]
    public Task ForeignFrame_GetsNoPermission() => InWindowAsync(async window =>
    {
        // Error 1 is a refusal; a question to the user would stay open.
        await window.OpenAsync(_own.Address + "frame?target=" + Uri.EscapeDataString(_foreign.Address + "locate"));
        await window.WaitAsync("fromFrame.length === 1");
        Assert.Equal("[\"error 1\"]", await window.JsAsync("fromFrame"));
    });

    [Theory]
    [InlineData("location.href = '{0}'", false, false)]
    [InlineData("location.href = '{0}'", true, true)]
    [InlineData("location.href = '/redirect?target=' + encodeURIComponent('{0}')", false, false)]
    [InlineData("void window.open('{0}')", false, false)]
    [InlineData("void window.open('{0}')", true, true)]
    [InlineData("location.href = 'ms-settings:printers'", true, false)]
    [InlineData("void window.open('ms-settings:printers')", true, false)]
    public Task ForeignAddress_DoesNotAppearInTheShell(string script, bool byUser, bool inDefaultBrowser) => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        window.Attempts.Clear();

        await window.JsAsync(string.Format(script, _foreign.Address), byUser);
        await TestComputer.WaitAsync(() => window.Attempts.Any(a => !a.StartsWith(_own.Address, StringComparison.Ordinal)));
        await Task.Delay(300, Ct);

        // WebView2 already sends the request while the shell decides. The answer is discarded.
        Assert.Equal(inDefaultBrowser ? [new Uri(_foreign.Address)] : [], window.DefaultBrowser);
        Assert.DoesNotContain("/executed", _foreign.Requests);
        Assert.Empty(window.Others);
        Assert.Equal(_own.Address, window.Web.Source);
        Assert.Equal("\"Test page\"", await window.JsAsync("document.title"));
    });

    [Fact]
    public Task SecondaryWindow_ShowsTheApplicationWithoutTheBridge() => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        await window.JsAsync("void window.open('/', '_blank')", byUser: true);
        await TestComputer.WaitAsync(() => Application.OpenForms.OfType<SecondaryWindow>().Any());

        var other = Assert.Single(window.Others);
        await TestWindow.WaitAsync(other, "document.readyState === 'complete'");
        Assert.Equal("false", await TestWindow.JsAsync(other, "'amhitz' in window"));
        await TestWindow.JsAsync(other, "send()");
        await Task.Delay(500, Ct);
        Assert.Equal("[]", await TestWindow.JsAsync(other, "answers"));

        // From there, too, nothing leads to foreign pages.
        await TestWindow.JsAsync(other, $"location.href = '{_foreign.Address}'");
        await Task.Delay(500, Ct);
        Assert.Equal(_own.Address, other.Source);
        Assert.DoesNotContain("/executed", _foreign.Requests);

        // Closing leaves the page as in a browser.
        Assert.DoesNotContain("/left", _own.Requests);
        Application.OpenForms.OfType<SecondaryWindow>().Single().Close();
        await TestComputer.WaitAsync(() => _own.Requests.Contains("/left"));
    });

    [Theory]
    [InlineData("void window.open('/file?pause=1500', '_blank')", true)]
    [InlineData("void window.open('/file', '_blank')", true)]
    [InlineData("location.href = '/file'", false)]
    [InlineData("save()", false)]
    public Task Download_ReceivesTheFileAndOpensNoEmptyWindow(string script, bool newWindow) => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        await window.JsAsync(script);

        var file = Path.Combine(window.Downloads, "report.txt");
        await TestComputer.WaitAsync(() => new FileInfo(file) is { Exists: true, Length: 200_000 });
        Assert.Equal(newWindow ? 1 : 0, window.ShownDownloads);
        Assert.Equal(newWindow ? 1 : 0, window.Others.Count);
        Assert.Empty(Application.OpenForms.OfType<SecondaryWindow>());
        await TestComputer.WaitAsync(() => window.Others.All(IsClosed));
        Assert.Equal("\"Test page\"", await window.JsAsync("document.title"));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PagePrinting_CanBeSwitchedOff(bool allowed) => InWindowAsync(async window =>
    {
        await window.OpenAsync(_own.Address);
        Assert.Equal(allowed ? "true" : "false", await window.JsAsync("window.print.toString().includes('native code')"));
    }, allowed);

    [Fact]
    public Task MainWindow_ComesBackAfterAFailureAndLeavesThePageAtTheEnd() => InThreadAsync(async () =>
    {
        using var window = CreateMainWindow(_own.Address);
        window.Show();
        await TestComputer.WaitAsync(() => window.Text == "Test page");

        await _own.StopAsync();
        View(window).Reload();
        await TestComputer.WaitAsync(() => Notice(window).Visible);
        Assert.Equal("Example", window.Text);

        await _own.RestartAsync();
        await TestComputer.WaitAsync(() => !Notice(window).Visible && window.Text == "Test page");

        // Reloading has left the page as well; whether that message arrived depends on when the server ended.
        var before = _own.Requests.Count(r => r == "/left");
        window.Close();
        await TestComputer.WaitAsync(() => window.IsDisposed);
        await TestComputer.WaitAsync(() => _own.Requests.Count(r => r == "/left") > before);
    });

    [Fact]
    public Task MainWindow_CanBeClosedWhileItStarts() => InThreadAsync(async () =>
    {
        using var window = CreateMainWindow(_own.Address);
        window.Show();
        window.Close();

        await TestComputer.WaitAsync(() => window.IsDisposed);
        await Task.Delay(1500, Ct);
    });

    [Fact]
    public async Task UnknownCertificate_CannotBeSkipped()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var own = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(own.Export(X509ContentType.Pfx), null);
        await using var pages = await TestPages.StartAsync(certificate);
        await InThreadAsync(async () =>
        {
            using var window = CreateMainWindow(pages.Address);
            window.Show();
            await TestComputer.WaitAsync(() => Notice(window).Visible);
            Assert.StartsWith("The certificate of the server is not accepted", Notice(window).Controls.OfType<Label>().Single().Text);
            Assert.Empty(pages.Requests);
            window.Close();
            await TestComputer.WaitAsync(() => window.IsDisposed);
        });
    }

    [Fact]
    public Task FailedModule_IsReportedAndEndsTheProgram() => InThreadAsync(async () =>
    {
        // The data folder is in use, as if another program had opened it.
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "printing")).FullName;
        using var blocked = File.Open(Path.Combine(folder, "client.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var window = CreateMainWindow(_own.Address, CreatePrinting());
        window.Show();
        await CloseDialogAsync(window);
        await TestComputer.WaitAsync(() => window.IsDisposed);
        Assert.Equal(1, window.ExitCode);
    });

    [Fact]
    public Task PrintWindow_SharesAPrinterAndThePageLearnsIt() => InThreadAsync(async () =>
    {
        PrintModule? module = null;
        using var window = CreateMainWindow(_own.Address, module = CreatePrinting());
        window.Show();
        await TestComputer.WaitAsync(() => window.Text == "Test page");
        var web = View(window);
        await TestWindow.JsAsync(web, "void (amhitz.on('printing.changed', () => changes++), amhitz.connect([1]).then(s => window.shell = s))");
        await TestWindow.WaitAsync(web, "window.shell?.capabilities.includes('printing.pair')");

        module.ShowWindow();
        var print = Application.OpenForms.OfType<PrintWindow>().Single();
        var choice = All<ComboBox>(print).Single(c => c.AccessibleName == "Sharing of Hall");
        choice.SelectedIndex = 2;
        Assert.Equal(PrinterSharing.Group, module.Client.GetPrinters().Single(p => p.Name == "Hall").Sharing);
        await TestWindow.WaitAsync(web, "changes === 1");
        print.Close();

        // Without a pairing the shared printer is no reason to keep running.
        window.Close();
        await TestComputer.WaitAsync(() => window.IsDisposed);
    });

    [Fact]
    public Task CommandsBelowThePage_AreReachableWithTheKeyboard() => InThreadAsync(async () =>
    {
        using var window = CreateMainWindow(_own.Address, CreatePrinting());
        window.Show();
        await TestComputer.WaitAsync(() => window.Text == "Test page");

        // The page has the focus, also when the window comes back after a dialog.
        var view = window.Controls.OfType<WebView2>().Single();
        Assert.Same(view, window.ActiveControl);

        // This is what WebView2 does when Tab leaves the last element of the page.
        Assert.True(window.SelectNextControl(view, forward: true, tabStopOnly: true, nested: true, wrap: true));
        Assert.Same(window.Controls.OfType<StatusStrip>().Single(), window.ActiveControl);

        window.Close();
        await TestComputer.WaitAsync(() => window.IsDisposed);
    });

    [Fact]
    public Task MainWindow_PrintsFromTheNotificationAreaAsWell() => InThreadAsync(async () =>
    {
        // Only the print client reaches the test server, not the view: printing does not depend on it.
        using var app = new TestApp();
        using var computer = new TestComputer(app);
        await computer.ReadyAsync();
        using var window = CreateMainWindow(TestComputer.Address.ToString(),
            new PrintModule(_ => computer.Client, m => new PrintWindow(m)));
        window.Show();
        await PrintAsync(count: 1);

        // With shared printers, closing only hides the window.
        window.Close();
        Assert.False(window.Visible);
        Assert.False(window.IsDisposed);
        await PrintAsync(count: 2);

        computer.Client.SetSharing(TestComputer.Hall, PrinterSharing.None);
        computer.Client.SetSharing(TestComputer.Office, PrinterSharing.None);
        window.Close();
        await TestComputer.WaitAsync(() => window.IsDisposed);

        async Task PrintAsync(int count)
        {
            var job = await computer.PrintAsync();
            computer.Client.Wake();
            await TestComputer.WaitAsync(() => computer.Client.Jobs.Any(j => j.Id == job.Id && j is { Status: LocalJobStatus.HandedOver, ReceiptPending: false }));
            Assert.Equal(count, computer.Printer.Prints.Count);
        }
    });

    [Fact]
    public Task SignOutThatAnotherProgramRefuses_KeepsPrinting() => InThreadAsync(async () =>
    {
        using var app = new TestApp();
        using var computer = new TestComputer(app);
        await computer.ReadyAsync();
        using var window = CreateMainWindow(TestComputer.Address.ToString(),
            new PrintModule(_ => computer.Client, m => new PrintWindow(m)));
        window.Show();
        await TestComputer.WaitAsync(() => window.Controls.OfType<WebView2>().SingleOrDefault()?.CoreWebView2 is not null);

        Assert.Equal(1, NativeMethods.SendMessage(window.Handle, NativeMethods.QueryEndSession, 0, 0));
        NativeMethods.SendMessage(window.Handle, NativeMethods.EndSession, 0, 0);

        Assert.False(window.IsDisposed);
        var job = await computer.PrintAsync();
        computer.Client.Wake();
        await TestComputer.WaitAsync(() => computer.Client.Jobs.Any(j => j.Id == job.Id && j is { Status: LocalJobStatus.HandedOver, ReceiptPending: false }));

        // Closing works as before: with shared printers it only hides the window.
        window.Close();
        Assert.False(window.Visible);
        Assert.False(window.IsDisposed);
        NativeMethods.SendMessage(window.Handle, NativeMethods.EndSession, 1, 0);
        Assert.True(window.IsDisposed);
    });

    [Fact]
    public Task ProfileStillInUse_IsWaitedFor() => InThreadAsync(async () =>
    {
        // After a crash the browser process of the former program holds this file for a moment.
        var profile = Directory.CreateDirectory(Path.Combine(_folder, "WebView2", "EBWebView")).FullName;
        var held = File.Open(Path.Combine(profile, "lockfile"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var window = CreateMainWindow(_own.Address);
        window.Show();
        await Task.Delay(1500, Ct);
        Assert.NotEqual("Test page", window.Text);

        await held.DisposeAsync();
        await TestComputer.WaitAsync(() => window.Text == "Test page");
        window.Close();
        await TestComputer.WaitAsync(() => window.IsDisposed);
    });

    [Fact]
    public Task SignOutDuringAHandover_WaitsForItsResult() => InThreadAsync(async () =>
    {
        using var app = new TestApp();
        using var computer = new TestComputer(app);
        await computer.ReadyAsync();
        using var window = CreateMainWindow(TestComputer.Address.ToString(),
            new PrintModule(_ => computer.Client, m => new PrintWindow(m)));
        window.Show();

        // A view that is still being created cannot be discarded without an error.
        await TestComputer.WaitAsync(() => window.Controls.OfType<WebView2>().SingleOrDefault()?.CoreWebView2 is not null);
        computer.Printer.Block(TestComputer.Hall);
        var job = await computer.PrintAsync();
        computer.Client.Wake();
        await TestComputer.WaitAsync(() => !computer.Printer.Prints.IsEmpty);

        // Windows asks every window, tells them the decision and then ends the program.
        var release = Task.Run(async () =>
        {
            await Task.Delay(500, Ct);
            computer.Printer.Release();
        }, Ct);
        Assert.Equal(1, NativeMethods.SendMessage(window.Handle, NativeMethods.QueryEndSession, 0, 0));
        NativeMethods.SendMessage(window.Handle, NativeMethods.EndSession, 1, 0);
        Assert.True(release.IsCompleted);

        computer.Start();
        Assert.Equal(LocalJobStatus.HandedOver, computer.Local(job).Status);
        await computer.StepAsync();
        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
        Assert.Single(computer.Printer.Prints);
    });

#if NET11_0
    [Fact]
    public async Task MissingRuntime_IsExplainedAndEndsTheProgram()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "WebView2 ignores the variable in an elevated program.");

        // The sample shell as a process: the variable makes WebView2 look for its runtime in an empty folder.
        Directory.CreateDirectory(_folder);
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "AmHitz.Sample.Shell.exe"));
        start.Environment["WEBVIEW2_BROWSER_EXECUTABLE_FOLDER"] = _folder;
        using var program = System.Diagnostics.Process.Start(start)!;
        try
        {
            await TestComputer.WaitAsync(() =>
            {
                program.Refresh();
                return program.HasExited || program.MainWindowHandle != 0;
            });
            Assert.False(program.HasExited);
            Assert.Equal("AmHitz Sample", program.MainWindowTitle);

            // Closing the question does not open the download page.
            program.CloseMainWindow();
            await program.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.Equal(1, program.ExitCode);
        }
        finally
        {
            if (!program.HasExited)
                program.Kill();
        }
    }
#endif

    [Fact]
    public void WindowCode_DoesNotKnowThePrintModule()
    {
        var source = Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "src");
        var files = new[] { "AmHitz.Shell", "AmHitz.Shell.Windows", "AmHitz.Shell.Mac" }
            .SelectMany(p => Directory.GetFiles(Path.Combine(source, p), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(d => d is "Printing" or "obj" or "bin"))
            .ToList();
        Assert.True(files.Count > 15);
        Assert.All(files, f =>
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotContain("PrintModule", text);
            Assert.DoesNotContain("PrintClient", text);
            Assert.DoesNotContain("PrintWindow", text);
            Assert.DoesNotContain("Shell.Printing", text);
        });
    }

    private static string SourceFile([CallerFilePath] string path = "") => path;

    private static CoreWebView2 View(Form window) => window.Controls.OfType<WebView2>().Single().CoreWebView2;

    private static Control Notice(Form window) => window.Controls.OfType<TableLayoutPanel>().Single();

    private static IEnumerable<T> All<T>(Control parent) => parent.Controls.Cast<Control>().SelectMany(All<T>).Concat(parent.Controls.OfType<T>());

    private static bool IsClosed(CoreWebView2 web)
    {
        try
        {
            _ = web.BrowserProcessId;
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>Presses Esc in the dialog that blocks the window.</summary>
    private static async Task CloseDialogAsync(Form window)
    {
        for (var i = 0; window.CanFocus || !window.Visible; i++)
        {
            Assert.True(i < 200, "No dialog appeared.");
            await Task.Delay(50, Ct);
        }

        NativeMethods.PostMessage(NativeMethods.GetLastActivePopup(window.Handle), NativeMethods.Close, 0, 0);
    }

    private static PrintModule CreatePrinting()
        => new(o => new PrintClient(o, new TestPrinter(), new TestProtector()), m => new PrintWindow(m));

    private ShellOptions CreateOptions(bool allowPrinting = true)
        => new ShellOptions { AppId = "amhitz.test", AppName = "Example", AppVersion = "2.0.0", DataDirectory = _folder, AllowPagePrinting = allowPrinting }.Validate();

    private MainWindow CreateMainWindow(string server, params IShellModule[] modules)
    {
        var store = new ShellStore(_folder);
        store.Save(new ShellSettings(new Uri(server), new WindowBounds(50, 50, 900, 700, false)));
        return new MainWindow(CreateOptions(), store, modules);
    }

    private Task InWindowAsync(Func<TestWindow, Task> check, bool allowPrinting = true) => InThreadAsync(async () =>
    {
        using var window = await TestWindow.OpenAsync(new Uri(_own.Address), CreateOptions(allowPrinting));
        await check(window);
    });

    /// <summary>WebView2 needs a thread of its own with a message loop.</summary>
    private static Task InThreadAsync(Func<Task> course)
    {
        var result = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            Application.EnableVisualStyles();
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

            // Otherwise Windows Forms would show an error dialog on which the test waits forever.
            Application.ThreadException += (_, e) => result.TrySetException(e.Exception);
            var run = course();
            while (!run.IsCompleted)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }

            result.TrySetFromTask(run);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static partial class NativeMethods
    {
        public const int Close = 0x0010;
        public const int QueryEndSession = 0x0011;
        public const int EndSession = 0x0016;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern nint GetLastActivePopup(nint window);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
    }

    private sealed class TestWindow : IWebHost, IDisposable
    {
        private readonly Form _form = new() { ShowInTaskbar = false, Width = 600, Height = 400 };
        private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
        private CoreWebView2Environment _environment = null!;
        private OriginBoundary _boundary = null!;
        private ShellOptions _options = null!;

        public CoreWebView2 Web => _web.CoreWebView2;

        public string Downloads { get; private set; } = "";

        /// <summary>All addresses the page wanted to go to.</summary>
        public ConcurrentBag<string> Attempts { get; } = [];

        public List<Uri> DefaultBrowser { get; } = [];

        public List<CoreWebView2> Others { get; } = [];

        public int ShownDownloads { get; private set; }

        public static async Task<TestWindow> OpenAsync(Uri server, ShellOptions options)
        {
            var boundary = new OriginBoundary(server);
            var window = new TestWindow { _boundary = boundary, _options = options, Downloads = Path.Combine(options.DataDirectory!, "Downloads") };
            window._form.Controls.Add(window._web);
            window._form.Show();
            window._environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(options.DataDirectory!, "WebView2"));
            await window._web.EnsureCoreWebView2Async(window._environment);
            Directory.CreateDirectory(window.Downloads);
            window.Web.Profile.DefaultDownloadFolderPath = window.Downloads;
            await WebView.RestrictAsync(window.Web, boundary, window, options.AllowPagePrinting, new Bridge(boundary, options, []));
            window.Web.NavigationStarting += (_, e) => window.Attempts.Add(e.Uri);
            window.Web.NewWindowRequested += (_, e) => window.Attempts.Add(e.Uri);
            return window;
        }

        public async Task OpenAsync(string address)
        {
            Web.Navigate(address);
            await WaitAsync("document.readyState === 'complete' && document.title === 'Test page'");
        }

        /// <summary>
        /// Runs a script. <c>ExecuteScriptAsync</c> is not suitable: it counts as an action of the user itself.
        /// </summary>
        /// <param name="byUser">As after a click.</param>
        /// <returns>Result as JSON.</returns>
        public static async Task<string> JsAsync(CoreWebView2 web, string script, bool byUser = false)
        {
            var answer = JsonElement.Parse(await web.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { expression = $"JSON.stringify({script})", userGesture = byUser })));
            Assert.False(answer.TryGetProperty("exceptionDetails", out _), answer.GetRawText());
            return answer.GetProperty("result").TryGetProperty("value", out var value) ? value.GetString()! : "";
        }

        public Task<string> JsAsync(string script, bool byUser = false) => JsAsync(Web, script, byUser);

        public Task WaitAsync(string condition) => WaitAsync(Web, condition);

        public static async Task WaitAsync(CoreWebView2 web, string condition)
        {
            for (var i = 0; await JsAsync(web, $"!!({condition})") != "true"; i++)
            {
                Assert.True(i < 200, $"Did not become true: {condition}");
                await Task.Delay(50, Ct);
            }
        }

        public void OpenInDefaultBrowser(Uri address) => DefaultBrowser.Add(address);

        public async Task<CoreWebView2> CreateWindowAsync(CoreWebView2WindowFeatures features)
        {
            var web = await SecondaryWindow.OpenAsync(_environment, features, _options, _boundary, this, null, () => ShownDownloads++);
            Others.Add(web);
            return web;
        }

        public void SetFullScreen(bool fullScreen)
        {
        }

        public void Dispose()
        {
            foreach (var open in Application.OpenForms.OfType<SecondaryWindow>().ToList())
                open.Dispose();
            _web.Dispose();
            _form.Dispose();
        }
    }
}
