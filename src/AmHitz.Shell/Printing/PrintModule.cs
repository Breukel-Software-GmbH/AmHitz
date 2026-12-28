using System.Text.Json;
using AmHitz.Client;
using AmHitz.Shell.Internal;

namespace AmHitz.Shell.Printing;

/// <summary>Window with connection, sharing and jobs. There is one implementation for each operating system.</summary>
internal interface IPrintWindow
{
    void Show();

    void Redraw();

    void Close();
}

/// <summary>Print client inside of the shell. It works independently of the page.</summary>
internal sealed class PrintModule : IShellModule
{
    public const string StatusMethod = "printing.status";
    public const string SetSharingMethod = "printing.setSharing";
    public const string PairMethod = "printing.pair";
    public const string ChangedEvent = "printing.changed";
    private const int MaxCodeLength = 20;

    private readonly Func<ClientOptions, PrintClient> _createClient;
    private readonly Func<PrintModule, IPrintWindow> _createWindow;
    private readonly CancellationTokenSource _end = new();
    private readonly Lock _lock = new();
    private PrintClient? _client;
    private IShellHost? _host;
    private IPrintWindow? _window;
    private Task _work = Task.CompletedTask;
    private string? _reported;
    private bool _questionOpen;

    public PrintModule(Func<ClientOptions, PrintClient> createClient, Func<PrintModule, IPrintWindow> createWindow)
    {
        _createClient = createClient;
        _createWindow = createWindow;
        Commands = [new ShellCommand(ShellText.Get("Print_Command"), ShellText.Get("Print_CommandHint"), ShowWindow)];
    }

    public event Action? StateChanged;

    public string Name => "printing";

    public IReadOnlyList<string> Methods { get; } = [StatusMethod, SetSharingMethod, PairMethod];

    public IReadOnlyList<ShellCommand> Commands { get; }

    public ShellModuleState State { get; private set; } = new();

    public PrintClient Client => _client ?? throw new InvalidOperationException("The module has not been started.");

    public ShellOptions Options => Host.Options;

    public Uri Server => Host.Server;

    private IShellHost Host => _host ?? throw new InvalidOperationException("The module has not been started.");

    public Task StartAsync(IShellHost host, CancellationToken ct)
    {
        _host = host;
        _client = _createClient(new ClientOptions
        {
            AppId = host.Options.AppId,
            AppName = host.Options.AppName,
            AppVersion = host.Options.AppVersion,
            DataDirectory = host.DataDirectory,
            Server = host.Options.Server,
            AllowHttp = host.Options.AllowHttp,
        });
        _client.Changed += Refresh;
        Refresh();
        _work = Task.Run(RunAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task<object?> InvokeAsync(string method, JsonElement data, CancellationToken ct)
        => method switch
        {
            StatusMethod => GetStatus(),
            SetSharingMethod => await SetSharingFromPageAsync(BridgeData.Read<SharingData>(data), ct),
            PairMethod => await PairAsync(BridgeData.Read<PairData>(data), ct),
            _ => throw new BridgeException(BridgeError.UnknownMethod),
        };

    public async Task<bool> ServerChangingAsync(Uri newServer, CancellationToken ct)
    {
        if (Client.Pairing is null)
            return true;
        if (!await Host.ConfirmAsync(ShellText.Get("Print_ChangeServer"), ShellText.Get("Print_ChangeServerText"), ShellText.Get("Server_Change"), ct))
            return false;

        await Client.UnpairAsync(ct);
        return true;
    }

    public Task<bool> PrepareExitAsync(CancellationToken ct)
    {
        _window?.Close();
        return Task.FromResult(true);
    }

    public async ValueTask DisposeAsync()
    {
        await _end.CancelAsync();
        if (_client is null)
            return;

        // From here on the state says that a running handover is still being completed.
        Refresh();
        await _work;
        _client.Changed -= Refresh;
        _client.Dispose();
    }

    public void ShowWindow()
    {
        _window ??= _createWindow(this);
        _window.Show();
    }

    /// <summary>The next call of <see cref="ShowWindow"/> creates a new window.</summary>
    public void ForgetWindow() => _window = null;

    /// <summary>Lines above the printers in the print window.</summary>
    public string DescribeConnection()
    {
        var state = Client.State;
        return string.Join('\n', new[]
        {
            ShellText.Get("Print_Connection", ClientText.Describe(state.Connection)),
            state.Message,
            ShellText.Get("Print_Server", Server),
            Client.Pairing is { } pairing ? ShellText.Get("Print_PairedAs", pairing.UserName, pairing.GroupName) : null,
        }.Where(l => !string.IsNullOrEmpty(l)));
    }

    public bool CanReconnect => Client.Pairing is not null
        && Client.State.Connection is ConnectionStatus.Disconnected or ConnectionStatus.NotPaired or ConnectionStatus.UpdateRequired;

    /// <summary>Pairs with a code that the user types into the print window.</summary>
    public async Task PairAsync(IShellDialogs dialogs)
    {
        while (await dialogs.AskTextAsync(ShellText.Get("Print_Code"), ShellText.Get("Print_CodeHint"), "", ShellText.Get("Print_PairAction")) is { Length: > 0 } code)
        {
            try
            {
                await RedeemAsync(code);
                return;
            }
            catch (ServerException ex)
            {
                await dialogs.ShowMessageAsync(ShellText.Get("Print_PairFailed"), ex.Message);
            }
        }
    }

    public async Task SetSharingAsync(IShellDialogs dialogs, string printer, PrinterSharing sharing)
    {
        try
        {
            Client.SetSharing(printer, sharing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await dialogs.ShowMessageAsync(ShellText.Get("Print_NotStored"), ex.Message);
        }
    }

    public async Task UnpairAsync(IShellDialogs dialogs)
    {
        if (!await dialogs.ConfirmAsync(ShellText.Get("Print_Unpair"), ShellText.Get("Print_UnpairText"), ShellText.Get("Print_UnpairAction")))
            return;

        try
        {
            if (!await Client.UnpairAsync())
                await dialogs.ShowMessageAsync(ShellText.Get("Print_NotInformed"), ShellText.Get("Print_NotInformedText"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await dialogs.ShowMessageAsync(ShellText.Get("Print_UnpairFailed"), ex.Message);
        }
    }

    private async Task RunAsync()
    {
        // Another server was set while this module was not part of the program. The address of the window may be a page
        // below the server of the pairing.
        if (Client.Pairing is { } pairing && !pairing.Server.IsBaseOf(Server))
            await ((Task)Client.UnpairAsync(_end.Token)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Client.RunAsync(_end.Token);
    }

    private PrintStatus GetStatus()
    {
        var state = Client.State;
        var notice = state.Connection switch
        {
            ConnectionStatus.NotPaired when Client.Pairing is not null => "tokenRejected",
            ConnectionStatus.NotPaired when state.Message is not null => "tokenUnreadable",
            ConnectionStatus.Disconnected => "serverUnreachable",
            ConnectionStatus.UpdateRequired => "updateRequired",
            _ => null,
        };
        return new PrintStatus(state.Connection == ConnectionStatus.NotPaired ? null : Client.Pairing?.DeviceId, notice, Client.GetPrinters());
    }

    private async Task<PrintStatus> SetSharingFromPageAsync(SharingData wish, CancellationToken ct)
    {
        // Only existing printers: otherwise a page could share one that is set up later.
        var printer = Client.GetPrinters().FirstOrDefault(p => p.Name == wish.Printer)
            ?? throw new BridgeException(BridgeError.Invalid);

        // Extending a sharing needs the user's agreement outside the web page.
        if (wish.Sharing > printer.Sharing)
        {
            if (_questionOpen)
                throw new BridgeException(BridgeError.Busy);

            _questionOpen = true;
            try
            {
                var text = ShellText.Get("Print_ShareText", wish.Printer,
                    AmHitzText.Describe(printer.Sharing), AmHitzText.Describe(wish.Sharing));
                if (!await Host.ConfirmAsync(ShellText.Get("Print_Share", Options.AppName), text, ShellText.Get("Print_ShareAction"), ct))
                    throw new BridgeException(BridgeError.Declined);
            }
            finally
            {
                _questionOpen = false;
            }
        }

        Client.SetSharing(wish.Printer, wish.Sharing);
        return GetStatus();
    }

    private async Task<PrintStatus> PairAsync(PairData wish, CancellationToken ct)
    {
        if (wish.Code.Length is 0 or > MaxCodeLength)
            throw new BridgeException(BridgeError.Invalid);
        if (_questionOpen)
            throw new BridgeException(BridgeError.Busy);

        _questionOpen = true;
        try
        {
            // Without this question an injected script could connect the computer to a foreign account.
            var text = ShellText.Get("Print_PairText", Server)
                + (Client.Pairing is { } former ? "\n\n" + ShellText.Get("Print_PairReplaces", former.UserName, former.GroupName) : "");
            if (!await Host.ConfirmAsync(ShellText.Get("Print_Pair", Options.AppName), text, ShellText.Get("Print_PairAction"), ct))
                throw new BridgeException(BridgeError.Declined);

            await RedeemAsync(wish.Code);
            return GetStatus();
        }
        finally
        {
            _questionOpen = false;
        }
    }

    /// <summary>
    /// Not cancelled when the page is left: the server would then have a device whose token nobody knows. The user has
    /// agreed to an address without HTTPS, or the developer has allowed it.
    /// </summary>
    private Task RedeemAsync(string code) => Client.PairAsync(code, Server, allowHttp: true, _end.Token);

    /// <summary>Called on any thread.</summary>
    private void Refresh()
    {
        bool forPage, forWindow;
        lock (_lock)
        {
            var status = GetStatus();
            var shared = status.Printers.Count(p => p.Sharing != PrinterSharing.None);
            var state = new ShellModuleState(DescribeState(shared), Client.State.Message, Client.Pairing is not null && shared > 0);
            forWindow = state != State;
            State = state;

            var report = JsonSerializer.Serialize(status, BridgeData.Json);
            forPage = report != _reported;
            _reported = report;
        }

        if (forWindow)
            StateChanged?.Invoke();
        if (forPage)
            Host.Raise(ChangedEvent);
        Host.Post(() => _window?.Redraw());
    }

    private string DescribeState(int shared)
    {
        if (_end.IsCancellationRequested && Client.Jobs.Any(j => j.Status == LocalJobStatus.HandingOver))
            return ShellText.Get("Print_Finishing");

        var connection = ClientText.Describe(Client.State.Connection);
        return Client.State.Connection != ConnectionStatus.Connected
            ? ShellText.Get("Print_State", connection)
            : ShellText.Get("Print_StateShared", connection, shared switch
            {
                0 => ShellText.Get("Print_SharedNone"),
                1 => ShellText.Get("Print_SharedOne"),
                _ => ShellText.Get("Print_SharedMany", shared),
            });
    }

    private sealed record SharingData(string Printer, PrinterSharing Sharing);

    private sealed record PairData(string Code)
    {
        public override string ToString() => nameof(PairData);
    }

    private sealed record PrintStatus(Guid? DeviceId, string? Notice, IReadOnlyList<PrinterShare> Printers);
}
