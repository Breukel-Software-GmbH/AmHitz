using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AmHitz.Shell.Internal;
using Microsoft.Web.WebView2.Core;

namespace AmHitz.Shell.Windows;

/// <summary>Desktop program around a web application.</summary>
public static class WindowsShell
{
    private const string RuntimePage = "https://developer.microsoft.com/microsoft-edge/webview2/consumer/";

    /// <summary>
    /// Shows the window and returns when the program is to end. A second start only brings the running program to the
    /// front.
    /// </summary>
    /// <param name="configure">Adds the modules, for example <c>modules => modules.AddPrinting()</c>.</param>
    /// <returns>Exit code for <c>Main</c>.</returns>
    /// <exception cref="ArgumentException">The options are wrong.</exception>
    /// <exception cref="InvalidOperationException"><c>Main</c> lacks the attribute <see cref="STAThreadAttribute"/>.</exception>
    public static int Run(ShellOptions options, Action<ShellModules>? configure = null)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Main needs the attribute [STAThread].");

        options = options.Validate();
        var modules = new ShellModules(options);
        configure?.Invoke(modules);

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // Programs with different ids or data folders do not disturb each other.
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{options.AppId}\n{options.DataDirectory}".ToUpperInvariant())))[..32];
        using var call = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\AmHitz-Shell-{id}", out var isFirst);
        if (!isFirst)
        {
            AllowSetForegroundWindow(-1);
            call.Set();
            return 0;
        }

        var dialogs = new WindowsDialogs(options.AppName, () => null);
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            if (dialogs.Confirm(ShellText.Get("Runtime_Missing"), ShellText.Get("Runtime_MissingText", options.AppName), ShellText.Get("Runtime_Download")))
                Process.Start(new ProcessStartInfo(RuntimePage) { UseShellExecute = true })?.Dispose();
            return 1;
        }

        try
        {
            var store = new ShellStore(options.DataDirectory!);
            if ((options.Server ?? store.Settings.Server) is null)
            {
                // These dialogs block, so the task has already completed.
                if (ServerPrompt.AskAsync(dialogs, options.AppName, null).GetAwaiter().GetResult() is not { } server)
                    return 0;
                store.Save(store.Settings with { Server = server });
            }

            using var window = new MainWindow(options, store, modules.All);
            var waiting = ThreadPool.RegisterWaitForSingleObject(call, (_, _) => window.Post(window.ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);
            Application.Run(window);
            waiting.Unregister(null);
            return window.ExitCode;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            dialogs.ShowMessage(ShellText.Get("StartFailed", options.AppName), ex.Message);
            return 1;
        }
    }

    /// <summary>Allows the program that is already running to bring its window to the front.</summary>
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
