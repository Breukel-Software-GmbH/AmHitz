using System.Runtime.InteropServices;
using System.Text;
using Spectre.Console;

namespace AmHitz.Client.Terminal;

/// <summary>A complete console program around <see cref="PrintClient"/>.</summary>
public static class TerminalClient
{
    /// <summary>Environment variable with the address of the server. It takes precedence over <see cref="ClientOptions.Server"/>.</summary>
    public const string ServerVariable = "AMHITZ_SERVER";

    /// <summary>Environment variable with a pairing code, only for the first start.</summary>
    public const string CodeVariable = "AMHITZ_CODE";

    /// <summary>Environment variable with another data folder.</summary>
    public const string DataVariable = "AMHITZ_DATA";

    /// <summary>Runs until the user quits or the system ends the program.</summary>
    /// <returns>The exit code of the program.</returns>
    public static async Task<int> RunAsync(string[] args, ClientOptions options, IPrintOutput output, ITokenProtector protector)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Length > 0)
        {
            // Arguments are visible in the process list; a pairing code has no business there.
            var help = args is ["--help" or "-h" or "/?"];
            (help ? Console.Out : Console.Error).WriteLine(ConsoleText.Get("Help",
                ServerVariable, CodeVariable, DataVariable, options.AppName));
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
            options = ApplyEnvironment(options, Environment.GetEnvironmentVariable);
            using var client = new PrintClient(options, output, protector);

            if (client.Pairing is null && Environment.GetEnvironmentVariable(CodeVariable) is { Length: > 0 } code)
            {
                if (client.LastServer is null)
                    throw new FormatException(ConsoleText.Get("ServerMissing", ServerVariable));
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
    }

    /// <exception cref="FormatException">With a message for the user.</exception>
    internal static ClientOptions ApplyEnvironment(ClientOptions options, Func<string, string?> environment)
    {
        if (environment(DataVariable) is { } data && !string.IsNullOrWhiteSpace(data))
            options = options with { DataDirectory = data.Trim() };
        if (environment(ServerVariable) is not { } address || string.IsNullOrWhiteSpace(address))
            return options;
        return ServerAddress.TryParse(address.Trim(), out var server)
            ? options with { Server = server }
            : throw new FormatException(ConsoleText.Get("InvalidServer", address));
    }
}
