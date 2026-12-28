using System.Diagnostics;
using System.Runtime.InteropServices;
using AmHitz.Shell.Internal;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AmHitz.Shell.Windows;

/// <summary>
/// Shows the web application and lets the modules work alongside. If one of them wants to keep running, the program stays
/// in the notification area after its window has been closed.
/// </summary>
internal sealed class MainWindow : Form, IShellView, IWebHost
{
    private const int MaxTrayText = 127;

    // HRESULT of ERROR_BUSY: the browser process of a program that was killed still holds the profile.
    private const int ProfileInUse = unchecked((int)0x800700AA);
    private const int MaxViewAttempts = 20;
    private static readonly TimeSpan ViewRetryInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ViewTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SignOutTimeout = TimeSpan.FromSeconds(4);

    private readonly ShellOptions _options;
    private readonly ShellStore _store;
    private readonly ShellSession _session;
    private readonly WindowsDialogs _dialogs;

    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    // Without TabStop the commands could not be reached with the keyboard.
    private readonly StatusStrip _bar = new() { ShowItemToolTips = true, TabStop = true };
    private readonly Label _notice = new() { AutoSize = true, Anchor = AnchorStyles.None, TextAlign = ContentAlignment.MiddleCenter, UseMnemonic = false };
    private readonly TableLayoutPanel _unreachable;
    private readonly ContextMenuStrip _trayMenu = new();
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _retry = new() { Interval = (int)RetryInterval.TotalMilliseconds };
    private readonly FullScreen _fullScreen;

    private CoreWebView2Environment? _environment;
    private WebView2? _web;
    private Task _opening = Task.CompletedTask;
    private bool _hasBar;
    private bool _trayHintShown;
    private bool _isClosing;
    private bool _isClosed;

    public MainWindow(ShellOptions options, ShellStore store, IReadOnlyList<IShellModule> modules)
    {
        _options = options;
        _store = store;
        _dialogs = new WindowsDialogs(options.AppName, () => this);
        _fullScreen = new FullScreen(this);
        _session = new ShellSession(options, store, modules, this);
        _session.Changed += ShowState;

        Text = options.AppName;
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        MinimumSize = LogicalToDeviceUnits(new Size(640, 480));

        var now = new Button { Text = ShellText.Get("Unreachable_Now"), AutoSize = true, Anchor = AnchorStyles.None };
        now.Click += (_, _) => LoadStartPage();
        _unreachable = new TableLayoutPanel { Dock = DockStyle.Fill, Visible = false, BackColor = SystemColors.Window, ColumnCount = 1, RowCount = 4 };
        _unreachable.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        _unreachable.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _unreachable.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _unreachable.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        _unreachable.Controls.Add(_notice, 0, 1);
        _unreachable.Controls.Add(now, 0, 2);
        _bar.Items.Add(_status);
        _bar.Visible = false;
        Controls.Add(_unreachable);
        Controls.Add(_bar);

        _tray = new NotifyIcon { Icon = Icon, Text = Shorten(options.AppName), ContextMenuStrip = _trayMenu };
        _tray.DoubleClick += (_, _) => ShowWindow();
        _tray.BalloonTipClicked += (_, _) => ShowWindow();

        _retry.Tick += (_, _) => LoadStartPage();
        Place();
    }

    public int ExitCode { get; private set; }

    IShellDialogs IShellView.Dialogs => _dialogs;

    /// <summary>Brings the window to the front, also from the notification area.</summary>
    public void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        ShowState();
    }

    public void Send(string json)
    {
        if (_web?.CoreWebView2 is { } web)
            WebView.Send(web, _session.Boundary, json);
    }

    /// <summary>Has no effect once the window is gone.</summary>
    public void Post(Action action)
    {
        try
        {
            BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // The program is ending.
        }
    }

    public void OpenInDefaultBrowser(Uri address)
        => Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    public Task<CoreWebView2> CreateWindowAsync(CoreWebView2WindowFeatures features)
        => SecondaryWindow.OpenAsync(_environment!, features, _options, _session.Boundary, this, Icon,
            () => _web?.CoreWebView2?.OpenDefaultDownloadDialog());

    public void SetFullScreen(bool fullScreen)
    {
        _bar.Visible = _hasBar && !fullScreen;
        _fullScreen.Set(fullScreen);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        // A dialog would otherwise appear before its window.
        await Task.Yield();
        try
        {
            await _session.StartAsync();
        }
        catch when (_isClosing)
        {
            return;
        }
        catch (Exception ex)
        {
            _dialogs.ShowMessage(ShellText.Get("StartFailed", _options.AppName), ex.Message);
            ExitCode = 1;
            await CloseAsync();
            return;
        }

        if (_isClosing)
            return;

        AddCommands();
        ShowState();
        await OpenViewAsync();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_isClosed || e.Cancel)
            return;

        // Windows only asks here, and another program may still refuse. The modules end in OnFormClosed.
        if (e.CloseReason == CloseReason.WindowsShutDown)
            return;

        e.Cancel = true;
        if (e.CloseReason == CloseReason.UserClosing && _session.KeepsRunning && !_isClosing)
            HideToTray();
        else
            _ = QuitAsync();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);

        // Now the session really ends. Windows leaves only a few seconds.
        if (e.CloseReason == CloseReason.WindowsShutDown && !_isClosed)
            _session.DisposeAsync().AsTask().Wait(SignOutTimeout);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
            _trayMenu.Dispose();
            _retry.Dispose();
        }

        base.Dispose(disposing);
    }

    private static string Shorten(string text) => text.Length <= MaxTrayText ? text : text[..MaxTrayText];

    private void AddCommands()
    {
        List<ShellCommand> commands = [.. _session.Commands];
        if (_session.CanChangeServer)
            commands.Add(new ShellCommand(ShellText.Get("Server_Command"), ShellText.Get("Server_CommandHint"), async () => await ChangeServerAsync()));

        _trayMenu.Items.Add(ShellText.Get("Tray_Open", _options.AppName), null, (_, _) => ShowWindow());
        foreach (var command in commands)
        {
            var button = new ToolStripButton(command.Text) { ToolTipText = command.Description };
            button.Click += (_, _) => command.Run();
            _bar.Items.Add(button);
        }

        foreach (var command in _session.Commands)
            _trayMenu.Items.Add(command.Text, null, (_, _) => command.Run());
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(ShellText.Get("Tray_Quit"), null, async (_, _) => await QuitAsync());
        _hasBar = _bar.Visible = commands.Count > 0;
    }

    /// <summary>Creates the view, at the start and after its browser process has failed.</summary>
    private async Task OpenViewAsync()
    {
        try
        {
            await (_opening = CreateViewAsync());
        }
        catch when (_isClosing)
        {
            // The window goes away without a view.
        }
        catch (Exception ex)
        {
            _dialogs.ShowMessage(ShellText.Get("StartFailed", _options.AppName), ex.Message);
            ExitCode = 1;
            await CloseAsync();
        }
    }

    private async Task CreateViewAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await TryCreateViewAsync();
                return;
            }
            catch (COMException ex) when (ex.HResult == ProfileInUse && attempt < MaxViewAttempts && !_isClosing)
            {
                _environment = null;
                await Task.Delay(ViewRetryInterval);
            }
        }
    }

    private async Task TryCreateViewAsync()
    {
        _session.Bridge.StartDocument();
        _web?.Dispose();
        _web = new WebView2 { Dock = DockStyle.Fill };
        Controls.Add(_web);
        _web.BringToFront();

        _environment ??= await CoreWebView2Environment.CreateAsync(null, Path.Combine(_store.DataDirectory, "WebView2"));
        await _web.EnsureCoreWebView2Async(_environment);

        // The bar was there first and would otherwise receive the focus.
        ActiveControl = _web;

        var isErrorPage = false;
        var isCertificateRefused = false;
        var web = _web.CoreWebView2;
        await WebView.RestrictAsync(web, _session.Boundary, this, _options.AllowPagePrinting, _session.Bridge);
        web.DocumentTitleChanged += (_, _) => Text = WebView.GetTitle(web, _options.AppName);
        web.ContentLoading += (_, e) => isErrorPage = e.IsErrorPage;
        web.NavigationStarting += (_, _) => isCertificateRefused = false;
        web.ServerCertificateErrorDetected += (_, e) => isCertificateRefused |= _session.Boundary.IsAllowed(e.RequestUri);
        web.NavigationCompleted += (_, e) =>
        {
            // A refused certificate leaves the window empty, without an error page and with a status that says nothing. A
            // download ends without success as well; then the page stays.
            if (isCertificateRefused && !e.IsSuccess)
                ShowUnreachable(CoreWebView2WebErrorStatus.CertificateIsInvalid);
            else if (isErrorPage && !e.IsSuccess)
                ShowUnreachable(e.WebErrorStatus);
            else if (!isErrorPage)
                HideUnreachable();
        };
        web.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                _environment = null;
                BeginInvoke(async () => await OpenViewAsync());
            }
            else if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
            {
                BeginInvoke(web.Reload);
            }
        };
        if (!_options.AllowPagePrinting)
            _web.KeyDown += WebView.SuppressPrintKey;
        LoadStartPage();
    }

    private void LoadStartPage()
    {
        _retry.Stop();
        _web?.CoreWebView2?.Navigate(_session.Boundary.Server.AbsoluteUri);
    }

    private void ShowUnreachable(CoreWebView2WebErrorStatus status)
    {
        var reason = status switch
        {
            CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect or CoreWebView2WebErrorStatus.CertificateExpired
                or CoreWebView2WebErrorStatus.CertificateIsInvalid or CoreWebView2WebErrorStatus.CertificateRevoked
                or CoreWebView2WebErrorStatus.ClientCertificateContainsErrors => "Unreachable_Certificate",
            CoreWebView2WebErrorStatus.HostNameNotResolved => "Unreachable_Name",
            _ => "Unreachable",
        };
        _notice.Text = $"{ShellText.Get(reason)}\n{_session.Boundary.Server}\n\n{ShellText.Get("Unreachable_Retry", _options.AppName, RetryInterval.TotalSeconds)}\n";
        Text = _options.AppName;
        _unreachable.Visible = true;
        _unreachable.BringToFront();
        _retry.Start();
    }

    private void HideUnreachable()
    {
        _retry.Stop();
        _unreachable.Visible = false;
    }

    private void ShowState()
    {
        var status = _session.Status;
        _status.Text = !_isClosing ? status : string.Join(" ", ShellText.Get("Closing", _options.AppName), status);
        _status.ToolTipText = _session.Detail;
        _tray.Text = Shorten(status.Length == 0 ? _options.AppName : $"{_options.AppName} – {status}");

        // A hidden window without an icon could no longer be reached.
        _tray.Visible = _session.KeepsRunning || !Visible;
    }

    private async Task ChangeServerAsync()
    {
        if (await ServerPrompt.AskAsync(_dialogs, _options.AppName, _session.Boundary.Server) is not { } server || server == _session.Boundary.Server)
            return;

        try
        {
            if (!await _session.ChangeServerAsync(server))
                return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.ShowMessage(ShellText.Get("Server_Change"), ex.Message);
            return;
        }

        await LeavePagesAsync();
        if (!_isClosing)
            await OpenViewAsync();
    }

    private void HideToTray()
    {
        Hide();
        ShowState();
        if (_trayHintShown)
            return;

        _trayHintShown = true;
        _tray.ShowBalloonTip(10000, ShellText.Get("Tray_Running", _options.AppName), ShellText.Get("Tray_RunningText"), ToolTipIcon.Info);
    }

    private async Task QuitAsync()
    {
        if (_isClosing)
            return;

        // An open question has to be answered first.
        if (_dialogs.IsOpen)
        {
            ShowWindow();
            return;
        }

        if (await _session.PrepareExitAsync())
            await CloseAsync();
    }

    private async Task CloseAsync()
    {
        if (_isClosing)
            return;

        _isClosing = true;
        SavePlace();
        _retry.Stop();
        ShowState();

        // A view that is still being created cannot be discarded without an error.
        await Task.WhenAny(_opening, Task.Delay(ViewTimeout));
        await LeavePagesAsync();
        await _session.DisposeAsync();
        _isClosed = true;
        Close();
    }

    private Task LeavePagesAsync()
        => Task.WhenAll([WebView.LeaveAsync(_web), .. Application.OpenForms.OfType<SecondaryWindow>().ToList().Select(w => w.CloseAsync())]);

    private void Place()
    {
        var bounds = _store.Settings.Window;
        var place = bounds is null ? Rectangle.Empty : new Rectangle(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        if (place.Width > 0 && Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(place)))
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = place;
        }
        else
        {
            Size = LogicalToDeviceUnits(new Size(1280, 860));
        }

        if (bounds is null or { Maximized: true })
            WindowState = FormWindowState.Maximized;
    }

    private void SavePlace()
    {
        var place = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        try
        {
            _store.Save(_store.Settings with
            {
                Window = new WindowBounds(place.X, place.Y, place.Width, place.Height, WindowState == FormWindowState.Maximized),
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Then the window appears next time as before.
        }
    }
}
