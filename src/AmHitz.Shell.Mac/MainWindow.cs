using AmHitz.Shell.Internal;
using AmHitz.Shell.Mac.Native;
using static AmHitz.Shell.Mac.Native.Cocoa;

namespace AmHitz.Shell.Mac;

/// <summary>
/// Shows the web application and lets the modules work alongside. Closed, the window is only hidden; whether the program
/// then keeps running is decided by <see cref="MacShell"/>.
/// </summary>
internal sealed class MainWindow : IShellView, IWebHost
{
    private const double BarHeight = 36;
    private const double Margin = 12;
    private const int GrowWithWindow = 2 | 16;

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NoticeDuration = TimeSpan.FromSeconds(15);

    private readonly ShellOptions _options;
    private readonly ShellStore _store;
    private readonly ShellSession _session;
    private readonly MacDialogs _dialogs;
    private readonly Guid? _webStore;
    private readonly Downloads _downloads;
    private readonly List<SecondaryWindow> _secondary = [];

    private readonly nint _content;
    private readonly nint _status = Controls.CreateLabel("");
    private readonly nint _showInFinder;
    private readonly nint _unreachable = New("NSStackView");
    private readonly nint _reason = Class("NSTextField").Send("wrappingLabelWithString:", String(""));

    private nint _bar;
    private bool _hasCommands;
    private WebView? _web;
    private (string Text, string? File)? _notice;
    private CancellationTokenSource _retry = new();
    private CancellationTokenSource _noticeEnd = new();
    private Task? _closing;

    /// <param name="webStore">Sign-in and cache under this id outlast the program; with <c>null</c> they do not.</param>
    /// <param name="downloads">Folder for downloaded files.</param>
    public MainWindow(ShellOptions options, ShellStore store, IReadOnlyList<IShellModule> modules, Guid? webStore, string downloads)
    {
        _options = options;
        _store = store;
        _webStore = webStore;
        _downloads = new Downloads(downloads, ReportDownload);
        _dialogs = new MacDialogs(() => Window);
        _session = new ShellSession(options, store, modules, this);
        _session.Changed += ShowState;

        Window = Controls.CreateWindow(options.AppName, 1280, 860, 640, 480);
        Place();
        _content = Window.Send("contentView");

        _showInFinder = Controls.CreateButton(ShellText.Get("Download_Show"), () =>
        {
            if (_notice?.File is { } file)
                Downloads.Show(file);
        });
        ObjectiveC.Set(_status, ObjectiveC.Selector("setContentHuggingPriority:forOrientation:"), 1f, 0);
        CreateBar([]);

        const int Center = 2;
        const int CenterText = 1;
        _reason.Send("setAlignment:", CenterText);
        _unreachable.Send("setOrientation:", 1);
        ObjectiveC.Send(_unreachable, ObjectiveC.Selector("setSpacing:"), 16d);
        _unreachable.Send("addView:inGravity:", _reason, Center);
        _unreachable.Send("addView:inGravity:", Controls.CreateButton(ShellText.Get("Unreachable_Now"), LoadStartPage), Center);
        _unreachable.Set("setHidden:", true);
        Controls.Place(_unreachable, _content, GetWebArea(), GrowWithWindow);
        ShowState();
    }

    /// <summary>State of the modules or of the window has changed.</summary>
    public event Action? Changed;

    public nint Window { get; }

    public WebView? Web => _web;

    public IReadOnlyList<SecondaryWindow> Secondary => _secondary;

    public IReadOnlyList<ShellCommand> Commands { get; private set; } = [];

    public ShellCommand? ServerCommand { get; private set; }

    public string Status => _status.Send("stringValue").Text();

    /// <summary>Text in place of the page; <c>null</c> as long as the page is visible.</summary>
    public string? Reason => _unreachable.Ask("isHidden") ? null : _reason.Send("stringValue").Text();

    public bool KeepsRunning => _session.KeepsRunning;

    IShellDialogs IShellView.Dialogs => _dialogs;

    public async Task StartAsync()
    {
        try
        {
            await _session.StartAsync();
        }
        catch when (_closing is not null)
        {
            return;
        }

        if (_closing is not null)
            return;

        Commands = [.. _session.Commands];
        if (_session.CanChangeServer)
            ServerCommand = new ShellCommand(ShellText.Get("Server_Command"), ShellText.Get("Server_CommandHint"), async () => await ChangeServerAsync());
        CreateBar(ServerCommand is null ? Commands : [.. Commands, ServerCommand]);
        ShowState();
        CreateView();
    }

    public void ShowWindow() => Controls.ShowInFront(Window);

    public void Send(string json) => _web?.Send(json);

    public void Post(Action action) => MainThread.Post(action);

    /// <summary>Changes the font size of the page.</summary>
    /// <param name="factor">0 restores the original size.</param>
    public void Zoom(double factor)
    {
        if (_web is null)
            return;

        var current = ObjectiveC.GetNumber(_web.View, ObjectiveC.Selector("pageZoom"));
        ObjectiveC.Send(_web.View, ObjectiveC.Selector("setPageZoom:"), factor == 0 ? 1 : Math.Clamp(current * factor, 0.5, 3));
    }

    /// <summary>Prints the page of the window that is in front.</summary>
    public void PrintPage()
    {
        var key = App.Send("keyWindow");
        var web = _secondary.FirstOrDefault(w => w.Window == key)?.Web ?? (key == Window && Reason is null ? _web : null);
        _ = web?.PrintAsync();
    }

    public void OpenInDefaultBrowser(Uri address)
        => Class("NSWorkspace").Send("sharedWorkspace").Send("openURL:", Url(address.AbsoluteUri));

    public nint CreateWindow(nint configuration, nint features, bool immediately)
    {
        var window = new SecondaryWindow(configuration, features, immediately, _session.Boundary, this, _options, w => _secondary.Remove(w));
        _secondary.Add(window);
        return window.Web.View;
    }

    public void TakeDownload(nint download) => _downloads.Take(download);

    public Task<bool> PrepareExitAsync() => _session.PrepareExitAsync();

    /// <summary>Leaves all pages and ends the modules.</summary>
    public Task CloseAsync() => _closing ??= EndAsync();

    private async Task EndAsync()
    {
        // The state has to know that the program is ending.
        await Task.Yield();
        SavePlace();
        _retry.Cancel();
        ShowState();
        await LeavePagesAsync();
        await _session.DisposeAsync();
    }

    private Task LeavePagesAsync()
        => Task.WhenAll([_web?.LeaveAsync() ?? Task.CompletedTask, .. _secondary.ToList().Select(w => w.CloseAsync())]);

    private async Task ChangeServerAsync()
    {
        ShowWindow();
        if (await ServerPrompt.AskAsync(_dialogs, _options.AppName, _session.Boundary.Server) is not { } server || server == _session.Boundary.Server)
            return;

        try
        {
            if (!await _session.ChangeServerAsync(server))
                return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await _dialogs.ShowMessageAsync(ShellText.Get("Server_Change"), ex.Message);
            return;
        }

        await LeavePagesAsync();
        if (_closing is null)
            CreateView();
    }

    private void CreateBar(IReadOnlyList<ShellCommand> commands)
    {
        if (_bar != 0)
            _bar.Send("removeFromSuperview");

        _hasCommands = commands.Count > 0;
        _bar = Controls.CreateStack(vertical: false, 8, [_status, _showInFinder, .. commands.Select(c =>
        {
            var button = Controls.CreateButton(c.Text, c.Run);
            button.Set("setToolTip:", c.Description ?? "");
            return button;
        })]);
        const int WidthAndTopMargin = 2 | 32;
        Controls.Place(_bar, _content, new Rect(Margin, 0, _content.GetArea("bounds").Width - 2 * Margin, BarHeight), WidthAndTopMargin);
    }

    private Rect GetWebArea()
    {
        var area = _content.GetArea("bounds");
        var bar = _hasCommands || _notice is not null ? BarHeight : 0;
        return new Rect(0, bar, area.Width, area.Height - bar);
    }

    private void CreateView()
    {
        _web?.Dispose();
        var configuration = WebView.CreateConfiguration(_webStore);
        var web = _web = new WebView(_session.Boundary, this, _options, configuration, _session.Bridge);
        configuration.Send("release");
        web.TitleChanged += () => Window.Set("setTitle:", web.Title);
        web.ContentShown += () => ShowPage(true);
        web.Unreachable += ShowUnreachable;
        Controls.Place(web.View, _content, GetWebArea(), GrowWithWindow);
        Window.Send("setInitialFirstResponder:", web.View);
        LoadStartPage();
    }

    private void LoadStartPage()
    {
        _retry.Cancel();
        _web?.Open(_session.Boundary.Server.AbsoluteUri);
    }

    private void ShowPage(bool visible)
    {
        _web!.View.Set("setHidden:", !visible);
        _unreachable.Set("setHidden:", visible);

        // Hidden, the page loses the keyboard focus and would get it back only by a click.
        if (visible && Window.Send("firstResponder") == Window)
            Window.Send("makeFirstResponder:", _web.View);
    }

    /// <param name="code">Error code of <c>NSURLError</c>.</param>
    private void ShowUnreachable(int code)
    {
        if (_closing is not null)
            return;

        var reason = code switch
        {
            <= -1200 and >= -1206 => "Unreachable_Certificate",
            -1003 or -1006 => "Unreachable_Name",
            _ => "Unreachable",
        };
        _reason.Set("setStringValue:",
            $"{ShellText.Get(reason)}\n{_session.Boundary.Server}\n\n{ShellText.Get("Unreachable_Retry", _options.AppName, RetryInterval.TotalSeconds)}");
        Window.Set("setTitle:", _options.AppName);
        ShowPage(false);
        After(RetryInterval, ref _retry, LoadStartPage);
    }

    private void ShowState()
    {
        var isClosing = _closing is not null;
        var status = _session.Status;
        _status.Set("setStringValue:", isClosing ? $"{ShellText.Get("Closing", _options.AppName)} {status}" : _notice?.Text ?? status);
        _status.Set("setToolTip:", _session.Detail);
        _showInFinder.Set("setHidden:", isClosing || _notice?.File is null);
        _bar.Set("setHidden:", !_hasCommands && _notice is null);
        _web?.View.Send("setFrame:", GetWebArea());
        _unreachable.Send("setFrame:", GetWebArea());
        Changed?.Invoke();
    }

    private void ReportDownload(string? file)
    {
        _notice = (file is null ? ShellText.Get("Download_Failed") : ShellText.Get("Download_Done", Path.GetFileName(file)), file);
        ShowState();
        After(NoticeDuration, ref _noticeEnd, () =>
        {
            _notice = null;
            ShowState();
        });
    }

    /// <summary>Runs something later unless the same source is used again or cancelled before.</summary>
    private static void After(TimeSpan delay, ref CancellationTokenSource source, Action action)
    {
        source.Cancel();
        source = new CancellationTokenSource();
        _ = RunAsync(source.Token);

        async Task RunAsync(CancellationToken ct)
        {
            await Task.Delay(delay, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (!ct.IsCancellationRequested)
                action();
        }
    }

    private void Place()
    {
        // At the first start the window fills the screen, later it stands as before.
        var area = Class("NSScreen").Send("mainScreen").GetArea("visibleFrame");
        if (_store.Settings.Window is { Width: > 0, Height: > 0 } bounds)
        {
            var screens = Class("NSScreen").Send("screens");
            for (var i = 0; i < screens.Send("count"); i++)
            {
                var screen = screens.Send("objectAtIndex:", i).GetArea("visibleFrame");
                if (bounds.X < screen.X + screen.Width && bounds.X + bounds.Width > screen.X
                    && bounds.Y < screen.Y + screen.Height && bounds.Y + bounds.Height > screen.Y)
                    area = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            }
        }

        ObjectiveC.Send(Window, ObjectiveC.Selector("setFrame:display:"), area, 0);
    }

    private void SavePlace()
    {
        const int FullScreen = 1 << 14;
        if ((Window.Send("styleMask") & FullScreen) != 0)
            return;

        var area = Window.GetArea("frame");
        try
        {
            _store.Save(_store.Settings with { Window = new WindowBounds((int)area.X, (int)area.Y, (int)area.Width, (int)area.Height, false) });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Then the window appears next time as before.
        }
    }
}
