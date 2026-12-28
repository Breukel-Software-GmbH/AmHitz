using AmHitz.Shell.Internal;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AmHitz.Shell.Windows;

/// <summary>What a web view needs from the window it lies in.</summary>
internal interface IWebHost
{
    void OpenInDefaultBrowser(Uri address);

    /// <summary>Returns the still empty view of a new window.</summary>
    Task<CoreWebView2> CreateWindowAsync(CoreWebView2WindowFeatures features);

    void SetFullScreen(bool fullScreen);
}

/// <summary>
/// Limits of every web view: only the configured server is shown, everything else opens in the default browser. Only the
/// main document of the main window reaches the bridge. WebView2 reports messages of frames through an event of their own,
/// to which nobody listens here.
/// </summary>
internal static class WebView
{
    private const string Connect = """
        receive => {
            const channel = window.chrome.webview;
            channel.addEventListener('message', e => receive(e.data));
            return message => channel.postMessage(message);
        }
        """;

    private static readonly TimeSpan LeaveTimeout = TimeSpan.FromSeconds(2);

    /// <param name="bridge">Only in the main window.</param>
    public static async Task RestrictAsync(CoreWebView2 web, OriginBoundary boundary, IWebHost host, bool allowPrinting, Bridge? bridge = null)
    {
        web.Settings.IsWebMessageEnabled = bridge is not null;
        web.Settings.AreHostObjectsAllowed = false;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.IsStatusBarEnabled = false;

        web.NavigationStarting += (_, e) =>
        {
            var target = boundary.GetTarget(e.Uri);
            if (target == NavigationTarget.Here)
                return;

            e.Cancel = true;
            if (target == NavigationTarget.DefaultBrowser && e.IsUserInitiated)
                host.OpenInDefaultBrowser(new Uri(e.Uri));
        };

        web.NewWindowRequested += async (_, e) =>
        {
            // Without an assigned window WebView2 now opens nothing.
            e.Handled = true;
            switch (boundary.GetTarget(e.Uri))
            {
                case NavigationTarget.Here:
                    using (e.GetDeferral())
                        e.NewWindow = await host.CreateWindowAsync(e.WindowFeatures);
                    break;
                case NavigationTarget.DefaultBrowser when e.IsUserInitiated:
                    host.OpenInDefaultBrowser(new Uri(e.Uri));
                    break;
            }
        };

        // Other programs are started only by OpenInDefaultBrowser.
        web.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;

        // A certificate that is not accepted cannot be clicked away.
        web.ServerCertificateErrorDetected += (_, e) => e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;

        // For a frame WebView2 names the main document. Frames get only what the page passes on with "allow", as in any browser.
        web.PermissionRequested += (_, e) =>
        {
            if (!boundary.IsAllowed(e.Uri))
                e.State = CoreWebView2PermissionState.Deny;
        };

        web.ContainsFullScreenElementChanged += (_, _) => host.SetFullScreen(web.ContainsFullScreenElement);

        if (!allowPrinting)
        {
            // Ctrl+P is handled by SuppressPrintKey.
            await web.AddScriptToExecuteOnDocumentCreatedAsync("window.print = () => { };");
            web.ContextMenuRequested += (_, e) =>
            {
                foreach (var item in e.MenuItems.Where(m => m.Name == "print").ToList())
                    e.MenuItems.Remove(item);
            };
        }

        if (bridge is null)
            return;

        await web.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript.Create(boundary, Connect));
        web.ContentLoading += (_, _) => bridge.StartDocument();
        web.WebMessageReceived += async (_, e) =>
        {
            if (await bridge.ProcessAsync(e.Source, e.WebMessageAsJson) is { } answer)
                Send(web, boundary, answer);
        };
    }

    /// <summary>
    /// Leaves the page as when a browser is closed, so that it can sign off from the server. If a view is merely
    /// discarded, its last messages may get lost.
    /// </summary>
    public static async Task LeaveAsync(WebView2? view)
    {
        try
        {
            if (view?.CoreWebView2 is not { } web || web.Source is "" or OriginBoundary.BlankPage)
                return;

            var left = new TaskCompletionSource();
            web.NavigationCompleted += (_, _) =>
            {
                if (web.Source == OriginBoundary.BlankPage)
                    left.TrySetResult();
            };
            web.Navigate(OriginBoundary.BlankPage);
            await Task.WhenAny(left.Task, Task.Delay(LeaveTimeout));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // The browser process has ended, and the page with it.
        }
    }

    public static void SuppressPrintKey(object? sender, KeyEventArgs e) => e.Handled = e is { Control: true, KeyCode: Keys.P };

    /// <summary>Title of the window. WebView2 reports pages without a title with their address.</summary>
    public static string GetTitle(CoreWebView2 web, string appName)
        => web.DocumentTitle is { Length: > 0 } title && !web.Source.EndsWith(title, StringComparison.OrdinalIgnoreCase) ? title : appName;

    public static void Send(CoreWebView2 web, OriginBoundary boundary, string json)
    {
        if (boundary.IsAllowed(web.Source))
            web.PostWebMessageAsJson(json);
    }
}
