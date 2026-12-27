namespace AmHitz.Shell.Internal;

/// <summary>What the session needs from the main window.</summary>
internal interface IShellView
{
    IShellDialogs Dialogs { get; }

    /// <summary>Brings the window to the front, for a question to the user.</summary>
    void ShowWindow();

    /// <summary>Delivers a message of the bridge to the main document.</summary>
    void Send(string json);

    /// <summary>Runs something later on the window thread.</summary>
    void Post(Action action);
}

/// <summary>
/// Server, bridge and modules behind a main window. Nothing here or in the window knows what a module does. Calls come
/// from the window thread.
/// </summary>
internal sealed class ShellSession : IAsyncDisposable
{
    private readonly ShellStore _store;
    private readonly IShellView _view;
    private readonly IReadOnlyList<IShellModule> _modules;
    private readonly CancellationTokenSource _end = new();
    private readonly List<IShellModule> _started = [];
    private Task? _stopped;

    public ShellSession(ShellOptions options, ShellStore store, IReadOnlyList<IShellModule> modules, IShellView view)
    {
        Options = options;
        _store = store;
        _modules = modules;
        _view = view;
        Use(options.Server ?? store.Settings.Server ?? throw new InvalidOperationException("There is no address yet."));
    }

    /// <summary>The state of a module has changed. Raised on the window thread.</summary>
    public event Action? Changed;

    public ShellOptions Options { get; }

    public OriginBoundary Boundary { get; private set; } = null!;

    public Bridge Bridge { get; private set; } = null!;

    public bool CanChangeServer => Options.Server is null;

    public IEnumerable<ShellCommand> Commands => _started.SelectMany(m => m.Commands);

    public string Status => Join(m => m.State.Text, " · ");

    public string Detail => Join(m => m.State.Detail, "\n");

    public bool KeepsRunning => _started.Any(m => m.State.KeepRunning);

    public async Task StartAsync()
    {
        foreach (var module in _modules)
        {
            _end.Token.ThrowIfCancellationRequested();

            // Disposed at the end even if its start fails halfway.
            _started.Add(module);
            module.StateChanged += ReportChange;
            await module.StartAsync(new Host(this, module), _end.Token);
        }
    }

    /// <returns><c>false</c> if the user wants to keep the server after all.</returns>
    public async Task<bool> ChangeServerAsync(Uri server)
    {
        foreach (var module in _started)
        {
            if (!await module.ServerChangingAsync(server, _end.Token))
                return false;
        }

        _store.Save(_store.Settings with { Server = server });
        Bridge.StartDocument();
        Use(server);
        return true;
    }

    /// <returns><c>false</c> if the user wants to stay.</returns>
    public async Task<bool> PrepareExitAsync()
    {
        foreach (var module in _started)
        {
            if (!await module.PrepareExitAsync(_end.Token))
                return false;
        }

        return true;
    }

    /// <summary>Ends the modules. Needs no window thread.</summary>
    public ValueTask DisposeAsync() => new(_stopped ??= Task.Run(StopAsync));

    private async Task StopAsync()
    {
        await _end.CancelAsync();
        await Task.WhenAll(_started.Select(async m => await m.DisposeAsync()));
    }

    private void Use(Uri server)
    {
        Boundary = new OriginBoundary(server);
        Bridge = new Bridge(Boundary, Options, _started);
    }

    private void ReportChange() => _view.Post(() => Changed?.Invoke());

    private string Join(Func<IShellModule, string?> text, string separator)
        => string.Join(separator, _started.Select(text).Where(t => !string.IsNullOrEmpty(t)));

    private sealed class Host : IShellHost
    {
        private readonly ShellSession _session;
        private readonly IShellModule _module;

        public Host(ShellSession session, IShellModule module)
        {
            _session = session;
            _module = module;
            DataDirectory = Directory.CreateDirectory(Path.Combine(session._store.DataDirectory, module.Name)).FullName;
        }

        public ShellOptions Options => _session.Options;

        public Uri Server => _session.Boundary.Server;

        public string DataDirectory { get; }

        public void Raise(string eventName)
        {
            if (!eventName.StartsWith(_module.Name + ".", StringComparison.Ordinal))
                throw new ArgumentException($"The event has to begin with '{_module.Name}.'.", nameof(eventName));

            Post(() =>
            {
                if (_session.Bridge.CreateEvent(eventName) is { } json)
                    _session._view.Send(json);
            });
        }

        public Task<bool> ConfirmAsync(string title, string text, string action, CancellationToken ct)
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async () =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    _session._view.ShowWindow();
                    var agreed = await _session._view.Dialogs.ConfirmAsync(title, text, action);
                    ct.ThrowIfCancellationRequested();
                    answer.SetResult(agreed);
                }
                catch (OperationCanceledException)
                {
                    answer.SetCanceled(ct);
                }
                catch (Exception ex)
                {
                    answer.SetException(ex);
                }
            });
            return answer.Task;
        }

        public void Post(Action action) => _session._view.Post(action);
    }
}
