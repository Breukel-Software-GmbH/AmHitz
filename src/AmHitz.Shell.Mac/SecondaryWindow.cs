using System.Runtime.InteropServices;
using AmHitz.Shell.Internal;
using AmHitz.Shell.Mac.Native;
using static AmHitz.Shell.Mac.Native.Cocoa;

namespace AmHitz.Shell.Mac;

/// <summary>
/// Window that the page opens itself, for example for a second screen. It has no bridge and appears only once it has
/// content: some links open a window that turns into nothing but a download.
/// </summary>
internal sealed class SecondaryWindow
{
    private static readonly unsafe nint Type = Callback.CreateClass("AmHitzSecondaryWindow",
        ("windowWillClose:", "v@:@", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Closes));

    private readonly nint _receiver;
    private readonly Action<SecondaryWindow> _closed;
    private Task? _closing;

    /// <param name="closed">Called as soon as the page has been left and the window discarded.</param>
    public SecondaryWindow(nint configuration, nint features, bool immediately, OriginBoundary boundary, IWebHost host,
        ShellOptions options, Action<SecondaryWindow> closed)
    {
        _closed = closed;
        Web = new WebView(boundary, host, options, configuration);
        Window = Controls.CreateWindow(options.AppName, GetSize(features, "width", 1200), GetSize(features, "height", 800), 200, 150);
        Window.Send("setContentView:", Web.View);
        _receiver = Callback.CreateObject(Type, this);
        Window.Send("setDelegate:", _receiver);

        Web.TitleChanged += () => Window.Set("setTitle:", Web.Title);
        Web.CloseRequested += () => Window.Send("close");
        Web.ContentShown += Show;
        Web.DownloadStarted += () =>
        {
            if (!Window.Ask("isVisible"))
                _ = CloseAsync();
        };
        if (immediately)
            Show();
    }

    public nint Window { get; }

    public WebView Web { get; }

    public Task CloseAsync() => _closing ??= DiscardAsync();

    private void Show()
    {
        if (_closing is null && !Window.Ask("isVisible"))
            Controls.ShowInFront(Window);
    }

    private async Task DiscardAsync()
    {
        Window.Send("orderOut:", 0);
        await Web.LeaveAsync();

        // The cause, for example an event of the view itself, has to be over as well.
        await Task.Yield();
        Window.Send("setDelegate:", 0);
        Callback.Remove(_receiver);
        Window.Send("setContentView:", 0);
        Web.Dispose();
        Window.Send("release");
        _closed(this);
    }

    private static double GetSize(nint features, string name, double fallback)
        => features.Send(name) is var number and not 0 ? ObjectiveC.GetNumber(number, ObjectiveC.Selector("doubleValue")) : fallback;

    [UnmanagedCallersOnly]
    private static void Closes(nint self, nint method, nint notification) => _ = Callback.Get<SecondaryWindow>(self).CloseAsync();
}
