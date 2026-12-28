using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AmHitz.Shell.Internal;
using AmHitz.Shell.Mac.Native;
using static AmHitz.Shell.Mac.Native.Cocoa;

namespace AmHitz.Shell.Mac;

/// <summary>Desktop program around a web application.</summary>
public static class MacShell
{
    /// <summary>The same as <c>LSMinimumSystemVersion</c> of the bundle, which macOS checks only for a bundle.</summary>
    private const int MinimumVersion = 15;

    /// <summary>
    /// Shows the window. Must be called on the first thread of the program, before any <c>await</c>. When the user quits,
    /// macOS ends the process; the method returns only if the program cannot start.
    /// </summary>
    /// <param name="configure">Adds the modules, for example <c>modules => modules.AddPrinting()</c>.</param>
    /// <returns>Exit code for <c>Main</c>.</returns>
    /// <exception cref="ArgumentException">The options are wrong.</exception>
    /// <exception cref="PlatformNotSupportedException">This is not macOS.</exception>
    public static int Run(ShellOptions options, Action<ShellModules>? configure = null)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("This shell runs only on macOS.");

        options = options.Validate();
        var modules = new ShellModules(options);
        configure?.Invoke(modules);

        if (GetRefusal(RuntimeInformation.ProcessArchitecture, Environment.OSVersion.Version) is { } refusal)
        {
            // The calls to macOS are written for Apple silicon and current versions, so another program has to show this.
            using var message = Process.Start("osascript",
                ["-e", "on run texts", "-e", "display alert (item 1 of texts)", "-e", "end run", ShellText.Get(refusal, options.AppName)]);
            message.WaitForExit();
            return 1;
        }

        new Application(options, modules.All).Run();
        return 0;
    }

    /// <summary>Name of the text that says why the program cannot run here; <c>null</c>: it can.</summary>
    internal static string? GetRefusal(Architecture processor, Version system)
        => processor != Architecture.Arm64 ? "Mac_Processor"
            : system.Major < MinimumVersion ? "Mac_Version"
            : null;
}

/// <summary>Start, menu and end of the program.</summary>
internal sealed class Application(ShellOptions options, IReadOnlyList<IShellModule> modules)
{
    private const int TerminateNow = 1;
    private const int TerminateLater = 2;
    private const int Shift = 1 << 17;
    private const int Control = 1 << 18;
    private const int Option = 1 << 19;
    private const int Command = 1 << 20;

    private static readonly unsafe nint Type = Callback.CreateClass("AmHitzApplication",
        ("applicationDidFinishLaunching:", "v@:@", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Launched),
        ("applicationShouldTerminateAfterLastWindowClosed:", "B@:@", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&LastWindowClosed),
        ("applicationShouldHandleReopen:hasVisibleWindows:", "B@:@B", (nint)(delegate* unmanaged<nint, nint, nint, byte, byte>)&Reopened),
        ("applicationShouldTerminate:", "Q@:@", (nint)(delegate* unmanaged<nint, nint, nint, nint>)&ShouldTerminate),
        ("applicationWillTerminate:", "v@:@", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Terminates),
        ("applicationSupportsSecureRestorableState:", "B@:@", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&Yes));

    private MainWindow? _window;
    private nint _activity;
    private int _exitCode;
    private bool _isEnding;

    public void Run()
    {
        const int WithDockAndMenu = 0;
        SynchronizationContext.SetSynchronizationContext(new MainThread());
        Class("NSWindow").Set("setAllowsAutomaticWindowTabbing:", false);
        App.Send("setActivationPolicy:", WithDockAndMenu);
        App.Send("setDelegate:", Callback.CreateObject(Type, this));
        CreateMenu();

        // A signal, for example from a script, does not interrupt a running handover either.
        using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, e =>
        {
            e.Cancel = true;
            Quit();
        });
        App.Send("run");
    }

    /// <summary>Sign-in and cache of different applications and data folders are separate.</summary>
    private Guid GetWebStore()
        => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{options.AppId}\n{options.DataDirectory}")).AsSpan(0, 16));

    /// <summary>
    /// The detour is necessary: called from the queue of the main thread, <c>terminate:</c> would hold up everything that
    /// it waits for.
    /// </summary>
    private static void Quit()
        => ObjectiveC.Send(App, ObjectiveC.Selector("performSelectorOnMainThread:withObject:waitUntilDone:"), ObjectiveC.Selector("terminate:"), 0, (byte)0);

    private async void OpenAsync()
    {
        try
        {
            var store = new ShellStore(options.DataDirectory!);
            if ((options.Server ?? store.Settings.Server) is null)
            {
                App.Send("activate");
                if (await ServerPrompt.AskAsync(new MacDialogs(() => 0), options.AppName, null) is not { } server)
                {
                    Quit();
                    return;
                }

                store.Save(store.Settings with { Server = server });
            }

            _window = new MainWindow(options, store, modules, GetWebStore(), Downloads.DefaultFolder);
            _window.Changed += KeepAwake;
            _window.ShowWindow();
            await _window.StartAsync();
            CreateMenu();
        }
        catch (Exception ex)
        {
            _exitCode = 1;
            App.Send("activate");
            await new MacDialogs(() => _window?.Window ?? 0).ShowMessageAsync(ShellText.Get("StartFailed", options.AppName), ex.Message);
            Quit();
        }
    }

    private async void EndAsync()
    {
        var ends = _exitCode != 0 || await _window!.PrepareExitAsync();
        if (ends)
            await _window!.CloseAsync();
        else
            _isEnding = false;
        App.Set("replyToApplicationShouldTerminate:", ends);
    }

    /// <summary>
    /// Without a window in the foreground macOS slows programs down, and jobs would arrive late. As long as a module has
    /// to work in the background, the program asks to be spared.
    /// </summary>
    private void KeepAwake()
    {
        const nint UserInitiatedAllowingSleep = 0x00EFFFFF;
        var process = Class("NSProcessInfo").Send("processInfo");
        if (_window!.KeepsRunning && _activity == 0)
        {
            _activity = process.Send("beginActivityWithOptions:reason:", UserInitiatedAllowingSleep, String(options.AppName)).Send("retain");
        }
        else if (!_window.KeepsRunning && _activity != 0)
        {
            process.Send("endActivity:", _activity);
            _activity.Send("release");
            _activity = 0;
        }
    }

    /// <summary>Called again as soon as the commands of the modules are known.</summary>
    internal void CreateMenu()
    {
        var bar = New("NSMenu");
        AddMenu(bar, options.AppName,
        [
            Item(ShellText.Get("Menu_About", options.AppName), "orderFrontStandardAboutPanel:"),
            Separator(),
            .. _window?.ServerCommand is { } server ? [Item(server.Text, server.Run), Separator()] : Array.Empty<nint>(),
            Item(ShellText.Get("Menu_Hide", options.AppName), "hide:", "h"),
            Item(ShellText.Get("Menu_HideOthers"), "hideOtherApplications:", "h", Command | Option),
            Item(ShellText.Get("Menu_ShowAll"), "unhideAllApplications:"),
            Separator(),
            Item(ShellText.Get("Menu_Quit", options.AppName), "terminate:", "q"),
        ]);

        List<nint> file = [.. (_window?.Commands ?? []).Select(c => Item(c.Text, c.Run))];
        if (options.AllowPagePrinting)
            file.Insert(0, Item(ShellText.Get("Menu_Print"), () => _window?.PrintPage(), "p"));
        if (file.Count > 0)
            AddMenu(bar, ShellText.Get("Menu_File"), file);

        // Without this menu the shortcuts have no effect in the page either.
        AddMenu(bar, ShellText.Get("Menu_Edit"),
        [
            Item(ShellText.Get("Menu_Undo"), "undo:", "z"),
            Item(ShellText.Get("Menu_Redo"), "redo:", "z", Command | Shift),
            Separator(),
            Item(ShellText.Get("Menu_Cut"), "cut:", "x"),
            Item(ShellText.Get("Menu_Copy"), "copy:", "c"),
            Item(ShellText.Get("Menu_Paste"), "paste:", "v"),
            Item(ShellText.Get("Menu_SelectAll"), "selectAll:", "a"),
        ]);
        AddMenu(bar, ShellText.Get("Menu_View"),
        [
            Item(ShellText.Get("Menu_Reload"), "reload:", "r"),
            Separator(),
            Item(ShellText.Get("Menu_ZoomIn"), () => _window?.Zoom(1.1), "+"),
            Item(ShellText.Get("Menu_ZoomOut"), () => _window?.Zoom(1 / 1.1), "-"),
            Item(ShellText.Get("Menu_ActualSize"), () => _window?.Zoom(0), "0"),
            Separator(),
            Item(ShellText.Get("Menu_FullScreen"), "toggleFullScreen:", "f", Command | Control),
        ]);
        App.Send("setWindowsMenu:", AddMenu(bar, ShellText.Get("Menu_Window"),
        [
            Item(ShellText.Get("Menu_Close"), "performClose:", "w"),
            Item(ShellText.Get("Menu_Minimize"), "performMiniaturize:", "m"),
            Separator(),
            Item(options.AppName, () => _window?.ShowWindow()),
        ]));
        App.Send("setMainMenu:", bar);
        bar.Send("release");
    }

    /// <returns>The new menu. It belongs to <paramref name="bar"/>.</returns>
    private static nint AddMenu(nint bar, string title, IReadOnlyList<nint> items)
    {
        var menu = Class("NSMenu").Send("alloc").Send("initWithTitle:", String(title));
        foreach (var item in items)
            menu.Send("addItem:", item);
        var entry = New("NSMenuItem");
        entry.Send("setSubmenu:", menu);
        bar.Send("addItem:", entry);
        entry.Send("release");
        menu.Send("release");
        return menu;
    }

    private static nint Separator() => Class("NSMenuItem").Send("separatorItem");

    /// <summary>
    /// Menu item that is handled by the element that has the focus. As with <c>separatorItem</c>, macOS releases it on its
    /// own once no menu holds it.
    /// </summary>
    private static nint Item(string title, string method, string key = "", int modifiers = Command)
    {
        var item = Class("NSMenuItem").Send("alloc")
            .Send("initWithTitle:action:keyEquivalent:", String(title), ObjectiveC.Selector(method), String(key));
        item.Send("setKeyEquivalentModifierMask:", modifiers);
        return item.Send("autorelease");
    }

    private static nint Item(string title, Action action, string key = "")
    {
        var item = Item(title, "trigger:", key);
        item.Send("setTarget:", Trigger.For(_ => action()));
        return item;
    }

    [UnmanagedCallersOnly]
    private static void Launched(nint self, nint method, nint notification) => Callback.Get<Application>(self).OpenAsync();

    /// <summary>If a module has to work in the background, the program keeps running without a window.</summary>
    [UnmanagedCallersOnly]
    private static byte LastWindowClosed(nint self, nint method, nint app)
        => Callback.Get<Application>(self)._window is { KeepsRunning: false } ? (byte)1 : (byte)0;

    /// <summary>A click in the Dock or a second start brings the window back.</summary>
    [UnmanagedCallersOnly]
    private static byte Reopened(nint self, nint method, nint app, byte withWindows)
    {
        if (withWindows == 0)
            Callback.Get<Application>(self)._window?.ShowWindow();
        return 1;
    }

    /// <summary>When the user signs out, macOS waits for the reply, so a running handover is still completed.</summary>
    [UnmanagedCallersOnly]
    private static nint ShouldTerminate(nint self, nint method, nint app)
    {
        var application = Callback.Get<Application>(self);
        if (application._window is null)
            return TerminateNow;

        if (!application._isEnding)
        {
            application._isEnding = true;
            application.EndAsync();
        }

        return TerminateLater;
    }

    /// <summary>macOS itself would always report success.</summary>
    [UnmanagedCallersOnly]
    private static void Terminates(nint self, nint method, nint notification) => Environment.Exit(Callback.Get<Application>(self)._exitCode);

    [UnmanagedCallersOnly]
    private static byte Yes(nint self, nint method, nint app) => 1;
}
