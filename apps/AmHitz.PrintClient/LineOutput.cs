using System.Globalization;
using AmHitz.Client;

namespace AmHitz.Terminal;

/// <summary>Without an interactive console, for example with redirected output: one line for each change.</summary>
internal static class LineOutput
{
    public static async Task RunAsync(TextWriter output, Client.PrintClient client, CancellationToken ct)
    {
        (ConnectionStatus, string?)? connection = null;
        var known = client.Jobs.ToDictionary(j => j.Id);
        while (!ct.IsCancellationRequested)
        {
            var state = client.State;
            if (connection != (state.Connection, state.Message))
            {
                connection = (state.Connection, state.Message);
                Write(ClientText.Describe(state.Connection), state.Message);
            }

            foreach (var job in client.Jobs.Reverse())
            {
                if (known.TryGetValue(job.Id, out var before) && (before.Status, before.Message) == (job.Status, job.Message))
                    continue;

                known[job.Id] = job;
                Write(ConsoleText.Get("JobLine", job.Title, job.Printer, ClientText.Describe(job.Status)), job.Message);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        void Write(string text, string? message)
            => output.WriteLine($"{DateTime.Now.ToString("G", CultureInfo.CurrentCulture)}  {text}{(message is null ? "" : $" – {message}")}");
    }
}
