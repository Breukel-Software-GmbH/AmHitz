using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;

namespace AmHitz.Client;

/// <summary>
/// Polls for jobs and prints them. The order prevents second copies: store the id of the print run, have the server
/// confirm the start, record the handover, print, store the result, acknowledge. A job that the server already delivers
/// with a print run is never printed, only acknowledged if the local store knows how that run ended.
/// </summary>
public sealed class PrintClient : IDisposable
{
    private const int MaxPrinters = 50;
    private const int MaxPrinterName = 200;
    private const int MaxStartRetries = 4;
    private static readonly TimeSpan MaxInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);
    private static readonly TimeSpan RenewInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(30);

    private readonly ClientOptions _options;
    private readonly IPrintOutput _output;
    private readonly TimeProvider _time;
    private readonly ClientStore _store;
    private readonly ServerConnection _server;
    private readonly ConcurrentDictionary<Guid, byte> _inProgress = new();
    private readonly ConcurrentDictionary<string, Task> _queues = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private (Guid DeviceId, IReadOnlyList<PrinterShare> Printers)? _reported;
    private TimeSpan _interval = TimeSpan.FromSeconds(4);
    private int _failures;
    private DateTime _nextRenewal;
    private volatile PrintClientState _state;

    /// <exception cref="ClientAlreadyRunningException">Another program uses the same data folder.</exception>
    public PrintClient(ClientOptions options, IPrintOutput output, ITokenProtector protector)
        : this(options, output, protector, null, TimeProvider.System)
    {
    }

    internal PrintClient(ClientOptions options, IPrintOutput output, ITokenProtector protector, HttpMessageHandler? handler, TimeProvider time)
    {
        if (options.Server is { } address)
        {
            options = ServerAddress.TryParse(address.ToString(), out var server)
                ? options with { Server = server }
                : throw new ArgumentException("The address of the server is invalid.", nameof(options));
        }

        _options = options;
        _output = output;
        _time = time;
        _store = new ClientStore(options.GetDataDirectory(), protector);
        _server = new ServerConnection(_store, handler);

        // The program was set to another server; the token of the former one is of no use there.
        if (options.Server is not null && _store.Pairing is { } pairing && pairing.Server != options.Server)
            _store.DeletePairing();

        _state = _store.Pairing is not null
            ? new PrintClientState(ConnectionStatus.Connecting)
            : new PrintClientState(ConnectionStatus.NotPaired, _store.TokenError is { } reason
                ? Format("TokenUnreadable", AmHitzText.Clean(reason).TrimEnd('.'))
                : null);
        _store.Changed += RaiseChanged;
    }

    /// <summary>State, jobs, pairing or sharing have changed. Called on any thread.</summary>
    public event Action? Changed;

    public PrintClientState State => _state;

    /// <summary><c>null</c> if the client is not paired.</summary>
    public Pairing? Pairing => _store.Pairing;

    /// <summary>Fixed address, or the one used last, even after the pairing has been removed.</summary>
    public Uri? LastServer => _options.Server ?? _store.LastServer;

    /// <summary>History, newest first.</summary>
    public IReadOnlyList<LocalJob> Jobs => _store.Jobs;

    internal ClientStore Store => _store;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>Printers of this computer with their sharing, shared ones first.</summary>
    public IReadOnlyList<PrinterShare> GetPrinters()
        => _output.GetPrinters()
            .Where(n => !string.IsNullOrWhiteSpace(n) && n.Length <= MaxPrinterName)
            .Distinct()
            .Select(n => new PrinterShare(n, _store.GetSharing(n)))
            .OrderBy(p => p.Sharing == PrinterSharing.None)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    public void SetSharing(string printer, PrinterSharing sharing)
    {
        _store.SetSharing(printer, sharing);
        Wake();
    }

    /// <summary>Redeems the pairing code. Only the device token is stored, not the code.</summary>
    /// <param name="server">
    /// Address chosen by the user; ignored if <see cref="ClientOptions.Server"/> is set. It may be the address of a page
    /// inside of the application: the client also asks the folders above it, and the pairing names the one that answered.
    /// </param>
    /// <param name="allowHttp">The user has explicitly agreed to a connection without HTTPS.</param>
    /// <exception cref="ServerException">With a message for the user.</exception>
    public async Task<Pairing> PairAsync(string code, Uri? server = null, bool allowHttp = false, CancellationToken ct = default)
    {
        var address = _options.Server ?? server ?? throw new ArgumentNullException(nameof(server));
        if (!allowHttp && !(_options.Server is not null && _options.AllowHttp) && !ServerAddress.IsProtected(address))
            throw new ServerException(null, null, ClientText.Get("Error_NotEncrypted"));

        var request = new PairingRequest(code.Trim(), _store.InstallationId, Environment.MachineName, PlatformName, _options.AppVersion);
        (address, var response) = _options.Server is null
            ? await FindAndPairAsync(address, request, ct)
            : (address, await _server.PairAsync(address, request, ct));
        if (response.Contract != PrintContract.Version)
            throw new ServerException(null, ErrorCode.ContractUnsupported, AmHitzText.Describe(ErrorCode.ContractUnsupported));

        var pairing = new Pairing(address, response.DeviceId, AmHitzText.Clean(response.UserName),
            AmHitzText.Clean(response.GroupName), response.TokenExpiresAt);
        try
        {
            _store.SavePairing(pairing, response.Token);
        }
        catch (CryptographicException ex)
        {
            throw new ServerException(null, null, Format("TokenNotStored", ex.Message), ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ServerException(null, null, Format("PairingNotStored", ex.Message), ex);
        }

        SetState(new PrintClientState(ConnectionStatus.Connecting));
        Wake();
        return pairing;
    }

    /// <summary>
    /// People copy the address of the page they are looking at. Its path cannot simply be cut off, because the
    /// application may have a prefix. The search stays on the same host and ends with the first answer of AmHitz.
    /// </summary>
    private async Task<(Uri Server, PairingResponse Response)> FindAndPairAsync(Uri entered, PairingRequest request, CancellationToken ct)
    {
        ServerException? first = null;
        for (var address = entered; ; address = new Uri(address, "../"))
        {
            try
            {
                return (address, await _server.PairAsync(address, request, ct));
            }
            catch (ServerException ex) when (ex.IsFromSomebodyElse && address.AbsolutePath != "/")
            {
                first ??= ex;
            }
            catch (ServerException ex) when (first is not null && !ex.IsFromAmHitz)
            {
                // Nothing found: the answer of the address that the user knows explains more.
                throw first;
            }
        }
    }

    /// <summary>Deletes the pairing on this computer and, if it can be reached, on the server.</summary>
    /// <returns><c>false</c> if the server could not be informed.</returns>
    public async Task<bool> UnpairAsync(CancellationToken ct = default)
    {
        var informed = true;
        try
        {
            await _server.UnpairAsync(ct);
        }
        catch (ServerException ex)
        {
            informed = ex.Status == HttpStatusCode.Unauthorized && ex.IsFromAmHitz;
        }

        _store.DeletePairing();
        SetState(new PrintClientState(ConnectionStatus.NotPaired));
        Wake();
        return informed;
    }

    /// <summary>Polls again at once, even after a refused token or during a waiting time.</summary>
    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // The next poll is already due.
        }
    }

    /// <summary>Works until it is cancelled. A running handover to the printer is still completed.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var interval = await StepAsync(ct);
                await _wake.WaitAsync(interval ?? Timeout.InfiniteTimeSpan, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        await Task.WhenAny(WhenIdleAsync(), Task.Delay(ShutdownTimeout, CancellationToken.None));
    }

    public void Dispose()
    {
        _store.Changed -= RaiseChanged;
        _store.Dispose();
        _server.Dispose();
    }

    /// <summary>Waits for all accepted jobs.</summary>
    internal Task WhenIdleAsync() => Task.WhenAll(_queues.Values);

    /// <summary>One poll. The result is the time until the next one; <c>null</c>: only after <see cref="Wake"/>.</summary>
    internal async Task<TimeSpan?> StepAsync(CancellationToken ct = default)
    {
        if (_store.Pairing is not { } pairing)
            return Halt(ConnectionStatus.NotPaired, null);

        try
        {
            var printers = GetPrinters().Take(MaxPrinters).ToList();
            if (_reported is not { } reported || reported.DeviceId != pairing.DeviceId || !reported.Printers.SequenceEqual(printers))
            {
                await _server.SetPrintersAsync(printers, ct);
                _reported = (pairing.DeviceId, printers);
            }

            var response = await _server.GetJobsAsync(ct);
            if (response.Contract != PrintContract.Version)
                return DemandUpdate(AmHitzText.Describe(ErrorCode.ContractUnsupported));

            _failures = 0;
            _interval = TimeSpan.FromSeconds(Math.Clamp(response.PollIntervalSeconds, 1, (int)MaxInterval.TotalSeconds));
            SetState(new PrintClientState(ConnectionStatus.Connected, LastContactAt: Now));

            Distribute(response.Jobs, ct);
            FinishVanished(response.Jobs);
            var failure = await SendPendingReceiptsAsync(ct);
            await RenewTokenAsync(response.TokenExpiresAt, ct);
            return failure is null ? _interval : throw failure;
        }
        catch (ServerException ex) when (ex.Status == HttpStatusCode.Unauthorized && ex.IsFromAmHitz)
        {
            return Halt(ConnectionStatus.NotPaired, AmHitzText.Describe(ErrorCode.DeviceTokenInvalid));
        }
        catch (ServerException ex) when (ex.Code == ErrorCode.ContractUnsupported)
        {
            return DemandUpdate(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The server may have been replaced and may not know the printers.
            _reported = null;
            var interval = GetRetryInterval(++_failures, (ex as ServerException)?.Status);
            SetState(new PrintClientState(ConnectionStatus.Disconnected, AmHitzText.Clean(ex.Message), _state.LastContactAt, interval));
            return interval;
        }
    }

    private static string PlatformName
        => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : Environment.OSVersion.Platform.ToString();

    private static string Format(string name, string value) => string.Format(CultureInfo.CurrentCulture, ClientText.Get(name), value);

    private void SetState(PrintClientState state)
    {
        _state = state;
        RaiseChanged();
    }

    /// <summary>A faulty display must not disturb the course of a job.</summary>
    private void RaiseChanged()
    {
        foreach (var subscriber in Changed?.GetInvocationList().Cast<Action>() ?? [])
        {
            try
            {
                subscriber();
            }
            catch (Exception)
            {
                // The subscriber has to deal with its own errors.
            }
        }
    }

    private TimeSpan? Halt(ConnectionStatus status, string? message)
    {
        _reported = null;
        _failures = 0;
        SetState(new PrintClientState(status, message ?? (_state.Connection == status ? _state.Message : null), _state.LastContactAt));
        return null;
    }

    /// <summary>Keeps asking slowly: during an update of the server the other version may answer only for a while.</summary>
    private TimeSpan DemandUpdate(string message)
    {
        Halt(ConnectionStatus.UpdateRequired, message);
        return MaxInterval;
    }

    private TimeSpan GetRetryInterval(int failures, HttpStatusCode? status)
        => status == HttpStatusCode.TooManyRequests
            ? MaxInterval
            : TimeSpan.FromSeconds(Math.Min(MaxInterval.TotalSeconds, _interval.TotalSeconds * Math.Pow(2, Math.Min(failures, 10))));

    /// <summary>One after the other for each printer; a hanging printer does not hold up the others.</summary>
    private void Distribute(IReadOnlyList<PendingJob> open, CancellationToken ct)
    {
        foreach (var job in open)
        {
            // Nobody knows what a status of a newer server means for printing.
            if (job.Status != JobStatus.Unknown && _inProgress.TryAdd(job.Id, 0))
                _queues[job.Printer] = ProcessAfterAsync(_queues.GetValueOrDefault(job.Printer, Task.CompletedTask), job, ct);
        }
    }

    private async Task ProcessAfterAsync(Task previous, PendingJob job, CancellationToken ct)
    {
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ForceYielding);
        var template = new LocalJob(job.Id, AmHitzText.Clean(job.Title), job.Printer, Now);
        try
        {
            await ProcessAsync(job, template, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client is being stopped. The server delivers the job again at the next start.
        }
        catch (Exception ex)
        {
            // Whether the job is still open is decided by the server at the next poll.
            Note(template, j => j.IsFinished ? j : j with { Detail = AmHitzText.Clean(ex.Message) });
        }
        finally
        {
            _inProgress.TryRemove(job.Id, out _);
        }
    }

    private async Task ProcessAsync(PendingJob job, LocalJob template, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var local = _store.FindJob(job.Id);
        if (local is { IsFinished: true })
        {
            // The poll was already under way when the result became certain, or the receipt was lost.
            await AcknowledgeAsync(Note(template, j => j with { ReceiptPending = true }), ct);
            return;
        }

        if (job.PrintRunId is { } started)
        {
            // "Handing over" is stored before printing. If it is not there, nothing went to the printer. Without a record
            // of this run its outcome may be known elsewhere, for example to a client with a copy of the data folder. A
            // receipt is final and would shut out that answer, so the deadline of the server decides instead.
            if (local is { Status: LocalJobStatus.Downloaded } && local.PrintRunId == started)
                await FailAsync(template, started, JobFailureReason.Interrupted, null, ct);
            return;
        }

        if (_store.GetSharing(job.Printer) == PrinterSharing.None)
        {
            await FailAsync(template, null, JobFailureReason.PrinterNotShared, null, ct);
            return;
        }

        if (!_output.GetPrinters().Contains(job.Printer))
        {
            await FailAsync(template, null, JobFailureReason.PrinterMissing, null, ct);
            return;
        }

        Note(template, j => j with { Status = LocalJobStatus.Received, Reason = null, Detail = null });
        var file = await _server.DownloadAsync(job.Id, job.Size, ct);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(file));
        if (!sha256.Equals(job.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new ServerException(null, ErrorCode.ChecksumMismatch, ClientText.Get("Error_FileChanged"));

        // An id from an earlier attempt still applies; the server allows only one per job.
        var printRun = local?.PrintRunId ?? Guid.NewGuid();
        _store.Change(template, j => j with { Status = LocalJobStatus.Downloaded, PrintRunId = printRun });
        await StartAsync(job.Id, new StartRequest(printRun, sha256), ct);

        // From here on nothing is cancelled any more, otherwise the outcome would remain open.
        try
        {
            _store.Change(template, j => j with { Status = LocalJobStatus.HandingOver });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await FailAsync(template, printRun, JobFailureReason.Interrupted, ex.Message, CancellationToken.None);
            return;
        }

        try
        {
            await Task.Factory.StartNew(() => _output.Print(job.Printer, template.Title, file),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            var (reason, detail) = ex is PrintOutputException known
                ? (known.Reason, known.Detail)
                : (JobFailureReason.OutcomeUnknown, ex.Message);
            await FailAsync(template, printRun, reason, detail, CancellationToken.None);
            return;
        }

        await AcknowledgeAsync(Note(template, j => j with
        {
            Status = LocalJobStatus.HandedOver,
            Reason = null,
            Detail = null,
            ReceiptPending = true,
        }), CancellationToken.None);
    }

    /// <summary>Repeats the call with the same id in case only the answer was lost.</summary>
    private async Task StartAsync(Guid jobId, StartRequest start, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await _server.StartAsync(jobId, start, CancellationToken.None);
                return;
            }
            catch (ServerException ex) when (ex.IsTransient && attempt < MaxStartRetries)
            {
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), _time, ct);
            }
        }
    }

    private Task FailAsync(LocalJob template, Guid? printRun, JobFailureReason reason, string? detail, CancellationToken ct)
        => AcknowledgeAsync(Note(template, j => j with
        {
            Status = LocalJobStatus.Failed,
            PrintRunId = printRun,
            Reason = reason,
            Detail = detail is null ? null : AmHitzText.Clean(detail),
            ReceiptPending = true,
        }), ct);

    /// <summary>Jobs that the server no longer delivers are finished there, for example expired.</summary>
    private void FinishVanished(IReadOnlyList<PendingJob> open)
    {
        foreach (var job in _store.Jobs)
        {
            if (job.IsFinished || _inProgress.ContainsKey(job.Id) || open.Any(o => o.Id == job.Id))
                continue;

            Note(job, j => j.PrintRunId is not null
                ? j with { Status = LocalJobStatus.Failed, Reason = JobFailureReason.Interrupted, Detail = null, ReceiptPending = true }
                : j with { Status = LocalJobStatus.Failed, Detail = j.Detail ?? ClientText.Get("EndedOnServer") });
        }
    }

    /// <summary>A receipt that the server cannot process holds up neither the others nor the renewal of the token.</summary>
    /// <returns>The first failure.</returns>
    private async Task<ServerException?> SendPendingReceiptsAsync(CancellationToken ct)
    {
        ServerException? failure = null;
        foreach (var job in _store.Jobs.Where(j => j.ReceiptPending && !_inProgress.ContainsKey(j.Id)))
        {
            try
            {
                await AcknowledgeAsync(job, ct);
            }
            catch (ServerException ex) when (ex.Status is not (null or HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests))
            {
                failure ??= ex;
            }
        }

        return failure;
    }

    private async Task AcknowledgeAsync(LocalJob job, CancellationToken ct)
    {
        try
        {
            await _server.AcknowledgeAsync(job.Id,
                new ReceiptRequest(job.Status == LocalJobStatus.HandedOver, job.PrintRunId, job.Reason, job.Detail), ct);
        }
        catch (ServerException ex) when (ex.IsFromAmHitz
            && ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.Gone
            && ex.Code is not (ErrorCode.ConcurrentChange or ErrorCode.ContractUnsupported))
        {
            // The server no longer has the job or has finished it differently; repeating changes nothing. The same status
            // from a proxy says nothing about the job, so the receipt is then sent again.
        }

        Note(job, j => j with { ReceiptPending = false });
    }

    /// <summary>
    /// The old token is valid until the new one is used. If the answer is lost or storing fails, the client stays paired
    /// and tries again later.
    /// </summary>
    private async Task RenewTokenAsync(DateTime expiresAt, CancellationToken ct)
    {
        if (expiresAt - Now > RenewBefore || Now < _nextRenewal || _store.Access is not { } access)
            return;

        _nextRenewal = Now + RenewInterval;
        try
        {
            var renewed = await _server.RenewTokenAsync(ct);
            _store.SaveToken(access.Token, renewed.Token, renewed.ExpiresAt);
        }
        catch (Exception ex) when (ex is ServerException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            // The poll itself has succeeded; the current token stays valid.
        }
    }

    /// <summary>For notes on which no print depends: a write error must not prevent the receipt.</summary>
    private LocalJob Note(LocalJob template, Func<LocalJob, LocalJob> change)
    {
        try
        {
            return _store.Change(template, change);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return _store.FindJob(template.Id) ?? change(template);
        }
    }
}
