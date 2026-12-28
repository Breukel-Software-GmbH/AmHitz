using System.Globalization;
using Spectre.Console;
using Spectre.Console.Rendering;
using static AmHitz.Client.Terminal.ConsoleText;

namespace AmHitz.Client.Terminal;

/// <summary>Operation in the console. The client keeps working meanwhile, even while a question is open.</summary>
internal sealed class ConsoleInterface : IDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(200);
    private static readonly PrinterSharing[] Sharings = [PrinterSharing.None, PrinterSharing.Owner, PrinterSharing.Group];

    private readonly IAnsiConsole _console;
    private readonly PrintClient _client;
    private readonly ClientOptions _options;
    private int _changes;

    public ConsoleInterface(IAnsiConsole console, PrintClient client, ClientOptions options)
    {
        _console = console;
        _client = client;
        _options = options;
        _client.Changed += CountChange;
    }

    public void Dispose() => _client.Changed -= CountChange;

    /// <summary>Returns when the user quits or the call is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            if (_client.Pairing is null && await PairAsync(ct))
                await SharePrintersAsync(ct);

            while (!ct.IsCancellationRequested)
            {
                var key = await ShowOverviewAsync(ct);
                var command = GetCommands().FirstOrDefault(c => char.ToUpperInvariant(c.Key) == char.ToUpperInvariant(key));
                if (command.Name == "Quit")
                    return;
                if (command.Run is { } run)
                    await run(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>Asks for address and pairing code. A fixed address is not asked for.</summary>
    /// <returns><c>true</c> after a successful pairing.</returns>
    public async Task<bool> PairAsync(CancellationToken ct)
    {
        _console.Write(new Rule($"[bold]{Text(Get("Pair_Title", _options.AppName))}[/]").LeftJustified());
        _console.MarkupLine(Text(Get("Pair_Hint")));
        _console.MarkupLine($"[grey]{Text(Get("Pair_Cancel"))}[/]");
        _console.WriteLine();

        while (true)
        {
            var server = _options.Server ?? await AskServerAsync(ct);
            var allowHttp = false;
            if (!ServerAddress.IsProtected(server) && !(_options.Server is not null && _options.AllowHttp))
            {
                _console.MarkupLine($"[yellow]{Text(Get("Pair_NotEncrypted", server))}[/]");
                allowHttp = await ConfirmAsync(Get("Pair_ConnectAnyway"), ct);
                if (!allowHttp && _options.Server is not null)
                    return false;
                if (!allowHttp)
                    continue;
            }

            var code = await _console.PromptAsync(new TextPrompt<string>(Text(Get("Pair_Code"))).AllowEmpty(), ct);
            if (string.IsNullOrWhiteSpace(code))
                return false;

            try
            {
                var pairing = await _client.PairAsync(code, server, allowHttp, ct);
                _console.MarkupLine($"[green]{Text(Get("Pair_Done", pairing.UserName, pairing.GroupName))}[/]");
                _console.WriteLine();
                return true;
            }
            catch (ServerException ex)
            {
                _console.MarkupLine($"[red]{Text(ex.Message)}[/]");
                _console.WriteLine();
            }
        }
    }

    /// <summary>Lets the user decide for each printer who may print on it.</summary>
    public async Task SharePrintersAsync(CancellationToken ct)
    {
        while (true)
        {
            var printers = _client.GetPrinters();
            if (printers.Count == 0)
            {
                _console.MarkupLine($"[yellow]{Text(Get("Share_NoPrinters"))}[/]");
                await WaitForKeyAsync(ct);
                return;
            }

            var done = new PrinterShare(string.Empty, PrinterSharing.None);
            var chosen = await _console.PromptAsync(new SelectionPrompt<PrinterShare>()
                .Title($"{Text(Get("Share_Title"))} [grey]{Text(Get("Share_Keys"))}[/]")
                .PageSize(15)
                .MoreChoicesText($"[grey]{Text(Get("Share_More"))}[/]")
                .UseConverter(p => ReferenceEquals(p, done)
                    ? $"[bold]{Text(Get("Share_Done"))}[/]"
                    : $"{Text(p.Name)} [grey]–[/] {Text(AmHitzText.Describe(p.Sharing))}")
                .AddChoices([done, .. printers])
                .AddCancelResult(done), ct);
            if (ReferenceEquals(chosen, done))
                return;

            _client.SetSharing(chosen.Name, await _console.PromptAsync(new SelectionPrompt<PrinterSharing>()
                .Title(Text(Get("Share_Who", chosen.Name)))
                .UseConverter(s => Text(AmHitzText.Describe(s)))
                .AddChoices(Sharings)
                .DefaultValue(chosen.Sharing)
                .AddCancelResult(chosen.Sharing), ct));
        }
    }

    /// <summary>Connection, shared printers and the latest jobs.</summary>
    public IRenderable CreateOverview()
    {
        var state = _client.State;
        var head = new Grid().AddColumn(new GridColumn().NoWrap()).AddColumn();
        head.AddRow(Text(Get("Head_Connection")), Describe(state));
        if (state.Message is { } message)
            head.AddRow("", Text(message));
        if (_client.Pairing is { } pairing)
        {
            head.AddRow(Text(Get("Head_Server")), Text(pairing.Server.ToString()));
            head.AddRow(Text(Get("Head_PairedAs")), $"{Text(pairing.UserName)} [grey]({Text(pairing.GroupName)})[/]");
        }

        if (state.LastContactAt is { } contact)
            head.AddRow(Text(Get("Head_LastContact")), Text(contact.ToLocalTime().ToString("T", CultureInfo.CurrentCulture)));

        var shared = _client.GetPrinters().Where(p => p.Sharing != PrinterSharing.None).ToList();
        head.AddRow(Text(Get("Head_Shared")), shared.Count == 0
            ? $"[yellow]{Text(Get("Head_NoPrinter"))}[/]"
            : string.Join("\n", shared.Select(p => $"{Text(p.Name)} [grey]({Text(AmHitzText.Describe(p.Sharing))})[/]")));

        var jobs = _client.Jobs;
        var space = Math.Max(3, _console.Profile.Height - 16 - Math.Max(1, shared.Count));
        var open = jobs.Count(j => !j.IsFinished);
        return new Rows(
            new Rule($"[bold]{Text(_options.AppName)}[/] [grey]{Text(_options.AppVersion)}[/]").LeftJustified(),
            head,
            CreateJobTable(jobs.Take(space), open == 0 ? Get("Jobs_Latest") : Get("Jobs_LatestOpen", open)),
            new Markup(string.Join("   ", GetCommands().Select(c => $"[bold invert] {c.Key} [/] {Text(Get($"Command_{c.Name}"))}"))));
    }

    private void CountChange() => Interlocked.Increment(ref _changes);

    /// <summary>The key of a command depends on the language.</summary>
    private List<(char Key, string Name, Func<CancellationToken, Task>? Run)> GetCommands()
    {
        var commands = new List<(char, string, Func<CancellationToken, Task>?)>();
        Add("Printers", SharePrintersAsync);
        Add("History", ShowHistoryAsync);
        if (_client.Pairing is not null && _client.State.Connection is ConnectionStatus.Disconnected or ConnectionStatus.NotPaired or ConnectionStatus.UpdateRequired)
        {
            Add("Reconnect", _ =>
            {
                _client.Wake();
                return Task.CompletedTask;
            });
        }

        Add("Pair", PairAsync);
        if (_client.Pairing is not null)
            Add("Unpair", UnpairAsync);
        Add("Quit", null);
        return commands;

        void Add(string name, Func<CancellationToken, Task>? run) => commands.Add((Get($"Key_{name}")[0], name, run));
    }

    private async Task<Uri> AskServerAsync(CancellationToken ct)
    {
        var question = new TextPrompt<string>(Text(Get("Pair_Server")))
            .Validate(e => ServerAddress.TryParse(e, out _), $"[red]{Text(Get("Pair_InvalidServer"))}[/]");
        if (_client.LastServer is { } last)
            question.DefaultValue(last.ToString());
        return ServerAddress.TryParse(await _console.PromptAsync(question, ct), out var server) ? server : throw new FormatException();
    }

    private async Task UnpairAsync(CancellationToken ct)
    {
        if (!await ConfirmAsync(Get("Unpair_Question"), ct))
            return;

        if (!await _client.UnpairAsync(ct))
        {
            _console.MarkupLine($"[yellow]{Text(Get("Unpair_NotInformed"))}[/]");
            await WaitForKeyAsync(ct);
        }
    }

    private async Task ShowHistoryAsync(CancellationToken ct)
    {
        _console.Clear();
        _console.Write(CreateJobTable(_client.Jobs, Get("Jobs_History")));
        await WaitForKeyAsync(ct);
    }

    /// <summary>Redraws only after changes and waits for a key.</summary>
    private async Task<char> ShowOverviewAsync(CancellationToken ct)
    {
        _console.Clear();
        return await _console.Live(CreateOverview()).AutoClear(true).StartAsync(async display =>
        {
            var shown = (Volatile.Read(ref _changes), _console.Profile.Width);
            while (!ct.IsCancellationRequested)
            {
                if (_console.Input.IsKeyAvailable() && _console.Input.ReadKey(intercept: true) is { } key)
                    return key.KeyChar == '\0' ? (char)key.Key : key.KeyChar;

                var now = (Volatile.Read(ref _changes), _console.Profile.Width);
                if (now != shown)
                {
                    shown = now;
                    display.UpdateTarget(CreateOverview());
                }

                await Task.Delay(RefreshInterval, CancellationToken.None);
            }

            return '\0';
        });
    }

    private static string Describe(PrintClientState state)
    {
        var text = Text(ClientText.Describe(state.Connection));
        return state.Connection switch
        {
            ConnectionStatus.Connected => $"[green]{text}[/]",
            ConnectionStatus.Connecting => text,
            ConnectionStatus.Disconnected when state.RetryIn is { } wait
                => $"[yellow]{text}[/] [grey]({Text(Get("RetryIn", Math.Round(wait.TotalSeconds)))})[/]",
            ConnectionStatus.Disconnected => $"[yellow]{text}[/]",
            _ => $"[red]{text}[/]",
        };
    }

    private static Table CreateJobTable(IEnumerable<LocalJob> jobs, string title)
    {
        var table = new Table { Border = TableBorder.Rounded, Title = new TableTitle(Text(title)), Expand = true };
        table.AddColumns(
            new TableColumn(Text(Get("Column_Time"))).NoWrap(),
            new TableColumn(Text(Get("Column_Job"))),
            new TableColumn(Text(Get("Column_Printer"))),
            new TableColumn(Text(Get("Column_Status"))));
        foreach (var job in jobs)
        {
            var color = job.Status switch
            {
                LocalJobStatus.HandedOver => "green",
                LocalJobStatus.Failed => "red",
                _ => "yellow",
            };
            table.AddRow(
                Text(job.ReceivedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
                Text(job.Title),
                Text(job.Printer),
                $"[{color}]{Text(ClientText.Describe(job.Status))}[/]"
                    + (job.ReceiptPending ? $" [grey]({Text(Get("ReceiptPending"))})[/]" : "")
                    + (job.Message is null ? "" : $"\n{Text(job.Message)}"));
        }

        if (table.Rows.Count == 0)
            table.AddRow("", $"[grey]{Text(Get("Jobs_None"))}[/]", "", "");
        return table;
    }

    private Task<bool> ConfirmAsync(string question, CancellationToken ct)
        => new ConfirmationPrompt(Text(question))
        {
            DefaultValue = false,
            Yes = Get("Key_Yes")[0],
            No = Get("Key_No")[0],
            InvalidChoiceMessage = $"[red]{Text(Get("Confirm_Invalid"))}[/]",
        }.ShowAsync(_console, ct);

    private async Task WaitForKeyAsync(CancellationToken ct)
    {
        _console.MarkupLine($"[grey]{Text(Get("AnyKey"))}[/]");
        await _console.Input.ReadKeyAsync(intercept: true, ct);
    }

    private static string Text(string text) => Markup.Escape(AmHitzText.Clean(text));
}
