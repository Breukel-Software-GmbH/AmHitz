using AmHitz.Shell;
#if WINDOWS
using AmHitz.Shell.Windows;
#else
using AmHitz.Shell.Mac;
#endif

namespace AmHitz.Sample;

internal static class Program
{
    /// <summary>
    /// Shows the sample application. Another address can be passed as an argument, for example
    /// <c>https://app.example.com</c>.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var options = new ShellOptions
        {
            AppId = "org.amhitz.sample",
            AppName = "AmHitz Sample",
            Server = new Uri(args.FirstOrDefault() ?? "http://localhost:5080"),
            // Only for this sample: a real application has a certificate.
            AllowHttp = true,
        };
#if WINDOWS
        return WindowsShell.Run(options, modules => modules.AddPrinting());
#else
        return MacShell.Run(options, modules => modules.AddPrinting());
#endif
    }
}
