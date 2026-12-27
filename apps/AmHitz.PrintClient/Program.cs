using System.Text;
using AmHitz.Client;
using AmHitz.Client.Terminal;
using AmHitz.PrintProgram;
#if WINDOWS
using AmHitz.Client.Windows;
#else
using AmHitz.Client.Mac;
#endif

ClientOptions options;
try
{
    options = Configuration.Load(AppContext.BaseDirectory);
}
catch (FormatException ex)
{
    Console.OutputEncoding = Encoding.UTF8;
    Console.Error.WriteLine(ex.Message);
    return 1;
}

#if WINDOWS
return await TerminalClient.RunAsync(args, options, new WindowsPrintOutput(), new DpapiTokenProtector());
#else
return await TerminalClient.RunAsync(args, options, new MacPrintOutput(), new KeychainTokenProtector(options.AppId));
#endif
