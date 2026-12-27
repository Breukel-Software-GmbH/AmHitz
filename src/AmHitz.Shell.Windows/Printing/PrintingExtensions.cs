using AmHitz.Client;
using AmHitz.Client.Windows;
using AmHitz.Shell.Printing;
using AmHitz.Shell.Windows.Printing;

namespace AmHitz.Shell.Windows;

public static class PrintingExtensions
{
    /// <summary>Prints jobs of the server on the printers of this computer and lets the page pair it and share printers.</summary>
    /// <param name="output">Default: <see cref="WindowsPrintOutput"/>.</param>
    public static ShellModules AddPrinting(this ShellModules modules, IPrintOutput? output = null)
        => modules.Add(new PrintModule(
            options => new PrintClient(options, output ?? new WindowsPrintOutput(), new DpapiTokenProtector()),
            module => new PrintWindow(module)));
}
