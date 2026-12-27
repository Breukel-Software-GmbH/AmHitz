using System.Runtime.InteropServices;
using System.Text.Json;
using AmHitz.Shell.Internal;
using AmHitz.Shell.Mac.Native;
using static AmHitz.Shell.Mac.Native.Cocoa;

namespace AmHitz.Shell.Mac;

/// <summary>What a web view needs from the program it lies in.</summary>
internal interface IWebHost
{
    void OpenInDefaultBrowser(Uri address);

    /// <summary>Returns the still empty view of a new window.</summary>
    /// <param name="configuration">The view has to be created with this configuration.</param>
    /// <param name="immediately">The window stays blank or is filled by its opener; there is no content to wait for.</param>
    nint CreateWindow(nint configuration, nint features, bool immediately);

    /// <summary>Takes over a download, which may outlive its view.</summary>
    void TakeDownload(nint download);
}

/// <summary>
/// A WKWebView with limits: only the configured server is shown, everything else opens in the default browser. Only the
/// main document of a view that has a bridge reaches it.
/// </summary>
internal sealed class WebView : IDisposable
{
    private const string Channel = "amhitz";
    private const string PrintChannel = "amhitzPrint";

    /// <summary>An answer belongs to its call and therefore never reaches a later document.</summary>
    private const string Connect = """
        receive => {
            const channel = window.webkit.messageHandlers.amhitz;
            window.addEventListener('amhitz-shell', e => receive(JSON.parse(e.detail)));
            return message => {
                channel.postMessage(JSON.stringify(message)).then(answer => { if (answer) receive(JSON.parse(answer)); }, () => { });
            };
        }
        """;

    /// <summary>WKWebView itself ignores <c>window.print</c>.</summary>
    private const string PrintScript = "window.print = () => window.webkit.messageHandlers.amhitzPrint.postMessage('');";

    private const int Cancel = 0;
    private const int Allow = 1;
    private const int Download = 2;
    private const int Deny = 2;

    private static readonly TimeSpan LeaveTimeout = TimeSpan.FromSeconds(2);

    private static readonly unsafe nint Type = Callback.CreateClass("AmHitzWebView",
        ("webView:decidePolicyForNavigationAction:decisionHandler:", "v@:@@@?", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&NavigationStarts),
        ("webView:decidePolicyForNavigationResponse:decisionHandler:", "v@:@@@?", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&ResponseArrives),
        ("webView:didCommitNavigation:", "v@:@@", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&ContentArrives),
        ("webView:didFailProvisionalNavigation:withError:", "v@:@@@", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&NavigationFails),
        ("webView:navigationAction:didBecomeDownload:", "v@:@@@", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&BecomesDownload),
        ("webView:navigationResponse:didBecomeDownload:", "v@:@@@", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&BecomesDownload),
        ("webViewWebContentProcessDidTerminate:", "v@:@", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ProcessEnds),
        ("webView:createWebViewWithConfiguration:forNavigationAction:windowFeatures:", "@@:@@@@", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint>)&WindowRequested),
        ("webViewDidClose:", "v@:@", (nint)(delegate* unmanaged<nint, nint, nint, void>)&PageCloses),
        ("webView:runJavaScriptAlertPanelWithMessage:initiatedByFrame:completionHandler:", "v@:@@@@?", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&PageReports),
        ("webView:runJavaScriptConfirmPanelWithMessage:initiatedByFrame:completionHandler:", "v@:@@@@?", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&PageAsks),
        ("webView:runJavaScriptTextInputPanelWithPrompt:defaultText:initiatedByFrame:completionHandler:", "v@:@@@@@?", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint, void>)&PageAsksForText),
        ("webView:runOpenPanelWithParameters:initiatedByFrame:completionHandler:", "v@:@@@@?", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&FileRequested),
        ("webView:requestMediaCapturePermissionForOrigin:initiatedByFrame:type:decisionHandler:", "v@:@@@q@?", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint, void>)&CaptureRequested),
        ("userContentController:didReceiveScriptMessage:replyHandler:", "v@:@@@?", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&MessageArrives),
        ("userContentController:didReceiveScriptMessage:", "v@:@@", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&PrintRequested),
        ("printOperationDidRun:success:contextInfo:", "v@:@B^v", (nint)(delegate* unmanaged<nint, nint, nint, byte, nint, void>)&Printed),
        ("observeValueForKeyPath:ofObject:change:context:", "v@:@@@^v", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&TitleArrives));

    private readonly OriginBoundary _boundary;
    private readonly IWebHost _host;
    private readonly string _appName;
    private readonly Bridge? _bridge;
    private readonly MacDialogs _dialogs;
    private readonly nint _receiver;
    private readonly nint _controller;
    private TaskCompletionSource? _left;
    private TaskCompletionSource<bool>? _printing;

    /// <param name="bridge">Only in the main window.</param>
    public WebView(OriginBoundary boundary, IWebHost host, ShellOptions options, nint configuration, Bridge? bridge = null)
    {
        _boundary = boundary;
        _host = host;
        _appName = options.AppName;
        _bridge = bridge;
        _dialogs = new MacDialogs(() => Window);
        _receiver = Callback.CreateObject(Type, this);

        // New windows need a controller of their own as well: the one passed along belongs to the opener and contains the
        // bridge.
        _controller = New("WKUserContentController");
        configuration.Send("setUserContentController:", _controller);
        var page = Class("WKContentWorld").Send("pageWorld");
        if (bridge is not null)
        {
            AddScript(BridgeScript.Create(boundary, Connect));
            _controller.Send("addScriptMessageHandlerWithReply:contentWorld:name:", _receiver, page, String(Channel));
        }

        if (options.AllowPagePrinting)
        {
            AddScript(PrintScript);
            _controller.Send("addScriptMessageHandler:contentWorld:name:", _receiver, page, String(PrintChannel));
        }

        View = ObjectiveC.Send(Class("WKWebView").Send("alloc"),
            ObjectiveC.Selector("initWithFrame:configuration:"), new Rect(0, 0, 800, 600), configuration);
        View.Send("setNavigationDelegate:", _receiver);
        View.Send("setUIDelegate:", _receiver);
        View.Send("addObserver:forKeyPath:options:context:", _receiver, String("title"), 0, 0);
    }

    /// <summary>A new page is shown. Downloads and failed calls do not count.</summary>
    public event Action? ContentShown;

    /// <summary>The page could not be loaded; with the error code of <c>NSURLError</c>.</summary>
    public event Action<int>? Unreachable;

    /// <summary>The call has become a download, for which nothing is shown.</summary>
    public event Action? DownloadStarted;

    /// <summary>The page wants to close its window.</summary>
    public event Action? CloseRequested;

    public event Action? TitleChanged;

    public nint View { get; private set; }

    public string Address => View.Send("URL").Address();

    /// <summary>Title of the window; the name of the application if the page has none.</summary>
    public string Title => View.Send("title").Text() is { Length: > 0 } title ? title : _appName;

    private nint Window => View.Send("window");

    /// <param name="store">Sign-in and cache under this id outlast the program; with <c>null</c> they do not.</param>
    public static nint CreateConfiguration(Guid? store)
    {
        var configuration = New("WKWebViewConfiguration");

        // The user has agreed to an address without HTTPS. Rewritten, it would belong to a foreign origin.
        configuration.Set("setUpgradeKnownHostsToHTTPS:", false);
        if (store is { } id)
        {
            var uuid = Class("NSUUID").Send("alloc").Send("initWithUUIDString:", String(id.ToString()));
            configuration.Send("setWebsiteDataStore:", Class("WKWebsiteDataStore").Send("dataStoreForIdentifier:", uuid));
            uuid.Send("release");
        }
        else
        {
            configuration.Send("setWebsiteDataStore:", Class("WKWebsiteDataStore").Send("nonPersistentDataStore"));
        }

        var preferences = configuration.Send("preferences");
        preferences.Set("setElementFullscreenEnabled:", true);

        // A covered or closed window keeps its connection to the server.
        preferences.Send("setInactiveSchedulingPolicy:", 2);
        return configuration;
    }

    public void Open(string address)
        => View.Send("loadRequest:", Class("NSURLRequest").Send("requestWithURL:", Url(address)));

    /// <summary>Sends an event of the bridge to the page.</summary>
    public void Send(string json)
    {
        if (_boundary.IsAllowed(Address))
        {
            View.Send("evaluateJavaScript:completionHandler:",
                String($"window.dispatchEvent(new CustomEvent('amhitz-shell', {{ detail: {JsonSerializer.Serialize(json)} }}))"), 0);
        }
    }

    /// <summary>Shows the print dialog for the page.</summary>
    /// <param name="file">Writes a PDF there instead, without a dialog.</param>
    /// <returns>Whether the page was handed over. At once <c>false</c> while another dialog is open.</returns>
    public Task<bool> PrintAsync(string? file = null)
    {
        if (_printing is { Task.IsCompleted: false } || View == 0)
            return Task.FromResult(false);

        var printing = _printing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var info = Class("NSPrintInfo").Send("sharedPrintInfo").Send("copy").Send("autorelease");
        if (file is not null)
        {
            info.Set("setJobDisposition:", "NSPrintSaveJob");
            info.Send("dictionary").Send("setObject:forKey:", FileUrl(file), String("NSJobSavingURL"));
        }

        var operation = View.Send("printOperationWithPrintInfo:", info);
        operation.Set("setShowsPrintPanel:", file is null);
        operation.Set("setShowsProgressPanel:", file is null);

        // Without a size WebKit prints blank pages.
        operation.Send("view").Send("setFrame:", View.GetArea("bounds"));
        operation.Send("runOperationModalForWindow:delegate:didRunSelector:contextInfo:",
            Window, _receiver, ObjectiveC.Selector("printOperationDidRun:success:contextInfo:"), 0);
        return printing.Task;
    }

    /// <summary>
    /// Leaves the page as when a browser is closed, so that it can sign off from the server. Merely discarding a view
    /// does not raise <c>pagehide</c>. An open print dialog is waited for.
    /// </summary>
    public async Task LeaveAsync()
    {
        if (_printing is { } printing)
            await printing.Task;
        if (View == 0 || Address is "" or OriginBoundary.BlankPage)
            return;

        _left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Open(OriginBoundary.BlankPage);
        await Task.WhenAny(_left.Task, Task.Delay(LeaveTimeout));
    }

    public void Dispose()
    {
        if (View == 0)
            return;

        View.Send("removeObserver:forKeyPath:", _receiver, String("title"));
        View.Send("setNavigationDelegate:", 0);
        View.Send("setUIDelegate:", 0);
        View.Send("stopLoading");
        _controller.Send("removeAllScriptMessageHandlers");
        View.Send("removeFromSuperview");
        View.Send("release");
        _controller.Send("release");
        View = 0;
        Callback.Remove(_receiver);
    }

    private static string GetTarget(nint action) => action.Send("request").Send("URL").Address();

    /// <summary>
    /// WebKit reports the origin of a document, not only its address. It is empty if the document runs in a sandbox.
    /// </summary>
    private static string GetOrigin(nint frame)
    {
        var origin = frame.Send("securityOrigin");
        var host = origin.Send("host").Text();
        if (host.Contains(':') && host[0] != '[')
            host = $"[{host}]";
        var port = origin.Send("port");
        return $"{origin.Send("protocol").Text()}://{host}{(port == 0 ? "" : $":{port}")}/";
    }

    /// <summary>
    /// Whether a click or key press is behind it. Officially WebKit reports only clicks on links; the exact information
    /// can disappear with a new version of macOS.
    /// </summary>
    private static bool IsByUser(nint action)
        => action.Ask("respondsToSelector:", ObjectiveC.Selector("_isUserInitiated"))
            ? action.Ask("_isUserInitiated")
            : action.Send("navigationType") == 0;

    private void AddScript(string source)
    {
        var script = ObjectiveC.Send(Class("WKUserScript").Send("alloc"),
            ObjectiveC.Selector("initWithSource:injectionTime:forMainFrameOnly:"), String(source), 0, (byte)1);
        _controller.Send("addUserScript:", script);
        script.Send("release");
    }

    private int Decide(nint action)
    {
        var target = GetTarget(action);
        if (action.Ask("shouldPerformDownload"))
        {
            // The address of a file created in the browser names no server; then it matters who created it.
            return _boundary.IsAllowed(target)
                || !target.StartsWith("http", StringComparison.Ordinal) && _boundary.IsAllowed(GetOrigin(action.Send("sourceFrame")))
                    ? Download
                    : Cancel;
        }

        // Without a target frame a new window is wanted, about which OpenWindow decides. Frames may show foreign content
        // but do not reach the bridge.
        var frame = action.Send("targetFrame");
        if (frame == 0 || !frame.Ask("isMainFrame"))
            return Allow;

        switch (_boundary.GetTarget(target))
        {
            case NavigationTarget.Here:
                return Allow;
            case NavigationTarget.DefaultBrowser when IsByUser(action):
                _host.OpenInDefaultBrowser(new Uri(target));
                break;
        }

        return Cancel;
    }

    private int DecideResponse(nint navigation)
    {
        var response = navigation.Send("response");
        var isAttachment = response.Ask("isKindOfClass:", Class("NSHTTPURLResponse"))
            && response.Send("valueForHTTPHeaderField:", String("Content-Disposition")).Text()
                .StartsWith("attachment", StringComparison.OrdinalIgnoreCase);
        if (!isAttachment && navigation.Ask("canShowMIMEType"))
            return Allow;

        return _boundary.IsAllowed(response.Send("URL").Address()) ? Download : Cancel;
    }

    private nint OpenWindow(nint configuration, nint action, nint features)
    {
        var target = GetTarget(action) is { Length: > 0 } address ? address : OriginBoundary.BlankPage;
        switch (_boundary.GetTarget(target))
        {
            case NavigationTarget.Here:
                return _host.CreateWindow(configuration, features, immediately: target == OriginBoundary.BlankPage);
            case NavigationTarget.DefaultBrowser when IsByUser(action):
                _host.OpenInDefaultBrowser(new Uri(target));
                break;
        }

        return 0;
    }

    private void ShowContent()
    {
        _bridge?.StartDocument();
        if (_left is null)
            ContentShown?.Invoke();
        else if (Address == OriginBoundary.BlankPage)
            _left.TrySetResult();
    }

    private async void Answer(nint message, nint reply)
    {
        reply = Callback.Keep(reply);
        string? answer = null;
        var frame = message.Send("frameInfo");
        var body = message.Send("body");
        if (frame.Ask("isMainFrame") && body.Ask("isKindOfClass:", Class("NSString")))
            answer = await _bridge!.ProcessAsync(GetOrigin(frame), body.Text());
        Callback.Invoke(reply, answer is null ? 0 : String(answer));
        Callback.Release(reply);
    }

    /// <summary>Messages and questions of the page. Foreign content in a frame gets the answer "no" at once.</summary>
    private async void Ask(nint text, nint frame, nint reply, bool withChoice)
    {
        reply = Callback.Keep(reply);
        var agreed = false;
        if (_boundary.IsAllowed(GetOrigin(frame)))
        {
            if (withChoice)
                agreed = await _dialogs.ConfirmAsync(text.Text(), "", "OK", isDefault: true);
            else
                await _dialogs.ShowMessageAsync(text.Text(), "");
        }

        Callback.Invoke(reply, agreed ? 1 : 0);
        Callback.Release(reply);
    }

    private async void AskForText(nint text, nint value, nint frame, nint reply)
    {
        reply = Callback.Keep(reply);
        var input = _boundary.IsAllowed(GetOrigin(frame)) ? await _dialogs.AskAsync(text.Text(), "", value.Text(), "OK") : null;
        Callback.Invoke(reply, input is null ? 0 : String(input));
        Callback.Release(reply);
    }

    private async void ChooseFile(nint parameters, nint reply)
    {
        reply = Callback.Keep(reply);
        var panel = Class("NSOpenPanel").Send("openPanel").Send("retain");
        panel.Set("setAllowsMultipleSelection:", parameters.Ask("allowsMultipleSelection"));
        panel.Set("setCanChooseDirectories:", parameters.Ask("allowsDirectories"));
        var chosen = await Callback.WaitAsync(
            block => panel.Send("beginSheetModalForWindow:completionHandler:", Window, block), (answer, _) => answer == 1);
        Callback.Invoke(reply, chosen ? panel.Send("URLs") : 0);
        panel.Send("release");
        Callback.Release(reply);
    }

    [UnmanagedCallersOnly]
    private static void NavigationStarts(nint self, nint method, nint web, nint action, nint reply)
        => Callback.Invoke(reply, Callback.Get<WebView>(self).Decide(action));

    [UnmanagedCallersOnly]
    private static void ResponseArrives(nint self, nint method, nint web, nint response, nint reply)
        => Callback.Invoke(reply, Callback.Get<WebView>(self).DecideResponse(response));

    [UnmanagedCallersOnly]
    private static void ContentArrives(nint self, nint method, nint web, nint navigation) => Callback.Get<WebView>(self).ShowContent();

    [UnmanagedCallersOnly]
    private static void NavigationFails(nint self, nint method, nint web, nint navigation, nint error)
    {
        // Cancelled calls and those that became a download do not belong to NSURLErrorDomain or carry -999.
        const int Cancelled = -999;
        if (error.Send("domain").Text() == "NSURLErrorDomain" && (int)error.Send("code") is var code and not Cancelled)
            Callback.Get<WebView>(self).Unreachable?.Invoke(code);
    }

    [UnmanagedCallersOnly]
    private static void BecomesDownload(nint self, nint method, nint web, nint cause, nint download)
    {
        var view = Callback.Get<WebView>(self);
        view._host.TakeDownload(download);
        view.DownloadStarted?.Invoke();
    }

    [UnmanagedCallersOnly]
    private static void ProcessEnds(nint self, nint method, nint web) => web.Send("reload");

    [UnmanagedCallersOnly]
    private static nint WindowRequested(nint self, nint method, nint web, nint configuration, nint action, nint features)
        => Callback.Get<WebView>(self).OpenWindow(configuration, action, features);

    [UnmanagedCallersOnly]
    private static void PageCloses(nint self, nint method, nint web) => Callback.Get<WebView>(self).CloseRequested?.Invoke();

    [UnmanagedCallersOnly]
    private static void PageReports(nint self, nint method, nint web, nint text, nint frame, nint reply)
        => Callback.Get<WebView>(self).Ask(text, frame, reply, withChoice: false);

    [UnmanagedCallersOnly]
    private static void PageAsks(nint self, nint method, nint web, nint text, nint frame, nint reply)
        => Callback.Get<WebView>(self).Ask(text, frame, reply, withChoice: true);

    [UnmanagedCallersOnly]
    private static void PageAsksForText(nint self, nint method, nint web, nint text, nint value, nint frame, nint reply)
        => Callback.Get<WebView>(self).AskForText(text, value, frame, reply);

    [UnmanagedCallersOnly]
    private static void FileRequested(nint self, nint method, nint web, nint parameters, nint frame, nint reply)
        => Callback.Get<WebView>(self).ChooseFile(parameters, reply);

    /// <summary>Camera and microphone are not supported.</summary>
    [UnmanagedCallersOnly]
    private static void CaptureRequested(nint self, nint method, nint web, nint origin, nint frame, nint kind, nint reply)
        => Callback.Invoke(reply, Deny);

    [UnmanagedCallersOnly]
    private static void MessageArrives(nint self, nint method, nint controller, nint message, nint reply)
        => Callback.Get<WebView>(self).Answer(message, reply);

    [UnmanagedCallersOnly]
    private static void PrintRequested(nint self, nint method, nint controller, nint message)
    {
        var view = Callback.Get<WebView>(self);
        if (message.Send("frameInfo").Ask("isMainFrame") && view.Window.Ask("isVisible"))
            _ = view.PrintAsync();
    }

    [UnmanagedCallersOnly]
    private static void Printed(nint self, nint method, nint operation, byte successful, nint context)
        => Callback.Get<WebView>(self)._printing?.TrySetResult(successful != 0);

    [UnmanagedCallersOnly]
    private static void TitleArrives(nint self, nint method, nint path, nint web, nint change, nint context)
        => Callback.Get<WebView>(self).TitleChanged?.Invoke();
}
