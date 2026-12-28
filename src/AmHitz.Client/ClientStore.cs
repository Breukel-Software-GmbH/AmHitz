using System.Security.Cryptography;
using System.Text.Json;

namespace AmHitz.Client;

/// <summary>
/// What survives a restart: pairing, shared printers and history. The device token is on the disk only in encrypted
/// form. At most one client runs per folder; a second one would take the jobs of the first for aborted.
/// </summary>
internal sealed class ClientStore : IDisposable
{
    private const int MaxHistory = 200;
    private const string SettingsFile = "settings.json";
    private const string JobsFile = "jobs.json";
    private static readonly JsonSerializerOptions Json = new(PrintContract.Json) { WriteIndented = true };

    private readonly Lock _lock = new();
    private readonly string _directory;
    private readonly ITokenProtector _protector;
    private readonly FileStream _instance;
    private Settings _settings;
    private List<LocalJob> _jobs;
    private string? _token;
    private bool _closed;

    /// <exception cref="ClientAlreadyRunningException">Another client uses the folder.</exception>
    public ClientStore(string directory, ITokenProtector protector)
    {
        _directory = Directory.CreateDirectory(directory).FullName;
        _protector = protector;
        try
        {
            _instance = new FileStream(Path.Combine(_directory, "client.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex)
        {
            throw new ClientAlreadyRunningException(ex);
        }

        try
        {
            _settings = Read<Settings>(SettingsFile) ?? new Settings();
            if (_settings.InstallationId == Guid.Empty)
            {
                _settings = _settings with { InstallationId = Guid.NewGuid() };
                Write(SettingsFile, _settings);
            }

            _token = OpenToken();
            _jobs = Read<List<LocalJob>>(JobsFile) ?? [];
            if (_jobs.Any(j => j.Status == LocalJobStatus.HandingOver))
            {
                _jobs = _jobs
                    .Select(j => j.Status == LocalJobStatus.HandingOver
                        ? j with { Status = LocalJobStatus.Failed, Reason = JobFailureReason.OutcomeUnknown, ReceiptPending = true }
                        : j)
                    .ToList();
                Write(JobsFile, _jobs);
            }
        }
        catch
        {
            _instance.Dispose();
            throw;
        }
    }

    /// <summary>Raised after every change, outside of the lock.</summary>
    public event Action? Changed;

    /// <summary>Permanent id of this computer and user.</summary>
    public Guid InstallationId => _settings.InstallationId;

    /// <summary>Why the stored token was not readable at the start.</summary>
    public string? TokenError { get; private set; }

    /// <summary><c>null</c> as long as there is no readable token.</summary>
    public Pairing? Pairing
    {
        get
        {
            lock (_lock)
                return _token is null ? null : _settings.Pairing;
        }
    }

    /// <summary>Address used last, even after the pairing has been removed.</summary>
    public Uri? LastServer
    {
        get
        {
            lock (_lock)
                return _settings.LastServer;
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<LocalJob> Jobs
    {
        get
        {
            lock (_lock)
                return [.. _jobs.AsEnumerable().Reverse()];
        }
    }

    public (Uri Server, string Token)? Access
    {
        get
        {
            lock (_lock)
                return _settings.Pairing is { } pairing && _token is { } token ? (pairing.Server, token) : null;
        }
    }

    public LocalJob? FindJob(Guid id)
    {
        lock (_lock)
            return _jobs.Find(j => j.Id == id);
    }

    /// <summary>A printer is not shared until the user decides otherwise.</summary>
    public PrinterSharing GetSharing(string printer)
    {
        lock (_lock)
            return _settings.Sharing.GetValueOrDefault(printer);
    }

    public void SetSharing(string printer, PrinterSharing sharing)
    {
        lock (_lock)
            Apply(_settings with { Sharing = new Dictionary<string, PrinterSharing>(_settings.Sharing) { [printer] = sharing } });
        Changed?.Invoke();
    }

    /// <summary>
    /// Stores a pairing. If it belongs to another user or group, the former sharing and open receipts no longer apply.
    /// </summary>
    public void SavePairing(Pairing pairing, string token)
    {
        lock (_lock)
        {
            var isOther = _settings.LastDeviceId != pairing.DeviceId;
            Apply(_settings with
            {
                Pairing = pairing,
                ProtectedToken = _protector.Protect(token),
                LastServer = pairing.Server,
                LastDeviceId = pairing.DeviceId,
                Sharing = isOther ? [] : _settings.Sharing,
            });
            _token = token;
            if (isOther)
                DiscardOpenJobs();
        }

        Changed?.Invoke();
    }

    /// <summary>Replaces <paramref name="former"/>. If another token applies by now, the client was paired again; then that one stays.</summary>
    public void SaveToken(string former, string token, DateTime expiresAt)
    {
        lock (_lock)
        {
            if (_settings.Pairing is not { } pairing || _token != former)
                return;

            Apply(_settings with { Pairing = pairing with { TokenExpiresAt = expiresAt }, ProtectedToken = _protector.Protect(token) });
            _token = token;
        }

        Changed?.Invoke();
    }

    public void DeletePairing()
    {
        lock (_lock)
        {
            Apply(_settings with { Pairing = null, ProtectedToken = null });
            _token = null;
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Adds the job or changes it. The new state applies in memory even if writing fails and throws an exception.
    /// </summary>
    public LocalJob Change(LocalJob template, Func<LocalJob, LocalJob> change)
    {
        LocalJob changed;
        try
        {
            lock (_lock)
            {
                var index = _jobs.FindIndex(j => j.Id == template.Id);
                changed = change(index < 0 ? template : _jobs[index]);
                if (index < 0)
                    _jobs.Add(changed);
                else
                    _jobs[index] = changed;

                for (var i = 0; _jobs.Count > MaxHistory && i < _jobs.Count;)
                {
                    if (_jobs[i] is { IsFinished: true, ReceiptPending: false })
                        _jobs.RemoveAt(i);
                    else
                        i++;
                }

                Write(JobsFile, _jobs);
            }
        }
        finally
        {
            Changed?.Invoke();
        }

        return changed;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_closed)
                return;

            _closed = true;
            _instance.Dispose();
        }
    }

    private void DiscardOpenJobs()
    {
        _jobs = _jobs
            .Select(j => j.IsFinished
                ? j with { ReceiptPending = false }
                : j with { Status = LocalJobStatus.Failed, Reason = JobFailureReason.DeviceRemoved, Detail = null, ReceiptPending = false })
            .ToList();
        Write(JobsFile, _jobs);
    }

    private void Apply(Settings settings)
    {
        Write(SettingsFile, settings);
        _settings = settings;
    }

    private string? OpenToken()
    {
        if (_settings.ProtectedToken is not { } value)
            return null;

        try
        {
            return _protector.Unprotect(value);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Copied settings, a reset password or a refused question of the keychain.
            TokenError = ex.Message;
            return null;
        }
    }

    private T? Read<T>(string file) where T : class
    {
        var path = Path.Combine(_directory, file);
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json);
        }
        catch (JsonException)
        {
            // Without a local history the client prints nothing twice: the server knows the started jobs.
            File.Move(path, path + ".damaged", overwrite: true);
            return null;
        }
    }

    /// <summary>
    /// Replaces the file in one step, so that a crash never leaves half a state behind. Afterwards the new state survives a
    /// power cut as well: a handover that is forgotten would be reported as "nothing was printed".
    /// </summary>
    private void Write<T>(string file, T content)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var path = Path.Combine(_directory, file);
        var fresh = path + ".new";
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using (var stream = new FileStream(fresh, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, content, Json);
                    stream.Flush(flushToDisk: true);
                }

                DurableFile.Replace(fresh, path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5)
            {
                // Virus scanners and search indexers briefly open freshly written files.
                Thread.Sleep(50);
            }
        }
    }

    private sealed record Settings
    {
        public Guid InstallationId { get; init; }

        public Uri? LastServer { get; init; }

        public Guid? LastDeviceId { get; init; }

        public Pairing? Pairing { get; init; }

        public string? ProtectedToken { get; init; }

        public Dictionary<string, PrinterSharing> Sharing { get; init; } = [];
    }
}
