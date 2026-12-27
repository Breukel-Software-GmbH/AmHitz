using System.Runtime.InteropServices;
using System.Text;
using AmHitz.Client;
using AmHitz.Terminal;
using Spectre.Console;
#if WINDOWS
using AmHitz.Client.Windows;
#else
using AmHitz.Client.Mac;
#endif

Console.OutputEncoding = Encoding.UTF8;

if (args.Length > 0)
{
    // Arguments are visible in the process list; a pairing code has no business there.
    var help = args is ["--help" or "-h" or "/?"];
    (help ? Console.Out : Console.Error).WriteLine(ConsoleText.Get("Help",
        Configuration.ServerVariable, Configuration.CodeVariable, Configuration.DataVariable, Configuration.FileName));
    return help ? 0 : 2;
}

using var stop = new CancellationTokenSource();
using var finished = new ManualResetEventSlim();
void Stop(PosixSignalContext signal)
{
    signal.Cancel = true;
    stop.Cancel();

    // When the window is closed, Windows ends the process as soon as this method returns.
    if (signal.Signal is PosixSignal.SIGHUP or PosixSignal.SIGTERM)
        finished.Wait(TimeSpan.FromSeconds(30));
}

using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);

try
{
    var options = Configuration.Load(AppContext.BaseDirectory, Environment.GetEnvironmentVariable);
#if WINDOWS
    var (output, protector) = (new WindowsPrintOutput(), new DpapiTokenProtector());
#else
    var (output, protector) = (new MacPrintOutput(), new KeychainTokenProtector(options.AppId));
#endif
    using var client = new PrintClient(options, output, protector);

    if (client.Pairing is null && Environment.GetEnvironmentVariable(Configuration.CodeVariable) is { Length: > 0 } code)
    {
        if (client.LastServer is null)
            throw new FormatException(ConsoleText.Get("ServerMissing", Configuration.ServerVariable));
        await client.PairAsync(code, client.LastServer, ct: stop.Token);
    }

    // The client gets an end of its own: it keeps working until the interface is closed.
    using var stopClient = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
    var work = client.RunAsync(stopClient.Token);
    if (AnsiConsole.Profile.Capabilities.Interactive && !Console.IsInputRedirected && !Console.IsOutputRedirected)
    {
        using var ui = new ConsoleInterface(AnsiConsole.Console, client, options);
        await ui.RunAsync(stop.Token);
    }
    else
    {
        await LineOutput.RunAsync(Console.Out, client, stop.Token);
    }

    stopClient.Cancel();
    if (client.Jobs.Any(j => j.Status == LocalJobStatus.HandingOver))
        Console.WriteLine(ConsoleText.Get("FinishingHandover"));
    await work;
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 0;
}
catch (Exception ex) when (ex is ServerException or ClientAlreadyRunningException or FormatException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ConsoleText.Get("DataDirectoryUnusable", ex.Message));
    return 1;
}
finally
{
    finished.Set();
}
