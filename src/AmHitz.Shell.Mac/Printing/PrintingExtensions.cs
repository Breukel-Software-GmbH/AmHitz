using AmHitz.Client;
using AmHitz.Client.Mac;
using AmHitz.Shell.Mac.Printing;
using AmHitz.Shell.Printing;

namespace AmHitz.Shell.Mac;

public static class PrintingExtensions
{
    /// <summary>Prints jobs of the server on the printers of this computer and lets the page pair it and share printers.</summary>
    /// <param name="output">Default: <see cref="MacPrintOutput"/>.</param>
    public static ShellModules AddPrinting(this ShellModules modules, IPrintOutput? output = null)
        => modules.Add(new PrintModule(
            options => new PrintClient(options, output ?? new MacPrintOutput(), new KeychainTokenProtector(options.AppId)),
            module => new PrintWindow(module)));
}
