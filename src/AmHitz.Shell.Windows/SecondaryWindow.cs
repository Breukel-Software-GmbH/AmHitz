using AmHitz.Shell.Internal;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AmHitz.Shell.Windows;

/// <summary>
/// Window that the page opens itself, for example for a second screen. It has no bridge and appears only once it has
/// content: some links open a window that turns into nothing but a download.
/// </summary>
internal sealed class SecondaryWindow : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly FullScreen _fullScreen;
    private readonly Action _showDownloads;
    private bool _downloads;
    private Task? _closing;
    private bool _isLeft;

    private SecondaryWindow(CoreWebView2WindowFeatures features, ShellOptions options, Icon? icon, Action showDownloads)
    {
        _showDownloads = showDownloads;
        _fullScreen = new FullScreen(this);
        Text = options.AppName;
        Icon = icon;
        ClientSize = features.HasSize ? new Size((int)features.Width, (int)features.Height) : LogicalToDeviceUnits(new Size(1200, 800));
        Controls.Add(_web);
    }

    public static async Task<CoreWebView2> OpenAsync(CoreWebView2Environment environment, CoreWebView2WindowFeatures features,
        ShellOptions options, OriginBoundary boundary, IWebHost main, Icon? icon, Action showDownloads)
    {
        var window = new SecondaryWindow(features, options, icon, showDownloads);
        try
        {
            // WebView2 needs a window handle even while the window is hidden.
            _ = window.Handle;
            _ = window._web.Handle;
            await window._web.EnsureCoreWebView2Async(environment);
            var web = window._web.CoreWebView2;
            await WebView.RestrictAsync(web, boundary, new Host(window, main), options.AllowPagePrinting);
            window.Connect(web, options);
            return web;
        }
        catch
        {
            window.Dispose();
            throw;
        }
    }

    /// <summary>Leaves the page and closes the window.</summary>
    public Task CloseAsync() => _closing ??= LeaveAndCloseAsync();

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_isLeft || e.Cancel || e.CloseReason == CloseReason.WindowsShutDown)
            return;

        e.Cancel = true;
        _ = CloseAsync();
    }

    private async Task LeaveAndCloseAsync()
    {
        // Closing again from within the event that announces it would have no effect.
        await Task.Yield();
        Hide();
        await WebView.LeaveAsync(_web);
        _isLeft = true;
        if (!IsDisposed)
            Close();
    }

    private void Connect(CoreWebView2 web, ShellOptions options)
    {
        web.DocumentTitleChanged += (_, _) => Text = WebView.GetTitle(web, options.AppName);
        web.WindowCloseRequested += (_, _) => Close();
        if (!options.AllowPagePrinting)
            _web.KeyDown += WebView.SuppressPrintKey;
        web.ContentLoading += (_, _) =>
        {
            if (!_downloads && !Visible && _closing is null)
                Show();
        };
        web.DownloadStarting += (_, e) =>
        {
            if (Visible)
                return;

            // The main window shows the progress. Closing this window would abort the download; it stays hidden until the
            // end, which WebView2 reports only to a window that has a document.
            _downloads = true;
            e.Handled = true;
            var download = e.DownloadOperation;
            download.StateChanged += (_, _) =>
            {
                if (download.State != CoreWebView2DownloadState.InProgress)
                    BeginInvoke(Close);
            };
            BeginInvoke(() =>
            {
                web.Navigate(OriginBoundary.BlankPage);
                _showDownloads();
            });
        };
    }

    private sealed class Host(SecondaryWindow window, IWebHost main) : IWebHost
    {
        public void OpenInDefaultBrowser(Uri address) => main.OpenInDefaultBrowser(address);

        public Task<CoreWebView2> CreateWindowAsync(CoreWebView2WindowFeatures features) => main.CreateWindowAsync(features);

        public void SetFullScreen(bool fullScreen) => window._fullScreen.Set(fullScreen);
    }
}
