using AmHitz.Shell.Mac.Native;
using Xunit.Runner.InProc.SystemConsole;

namespace AmHitz.Tests;

/// <summary>On macOS the first thread belongs to the windows; the tests run beside it.</summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsMacOS())
            return TestAsync(args).GetAwaiter().GetResult();

        const int WithoutDock = 1;
        SynchronizationContext.SetSynchronizationContext(new MainThread());
        Cocoa.App.Send("setActivationPolicy:", WithoutDock);
        _ = Task.Run(async () => Environment.Exit(await TestAsync(args)));
        Cocoa.App.Send("run");
        return 1;
    }

    private static async Task<int> TestAsync(string[] args) => await ConsoleRunner.Run(args);
}
