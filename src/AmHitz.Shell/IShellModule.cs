using System.Text.Json;

namespace AmHitz.Shell;

/// <summary>
/// Gives the web page a device function. The shell passes on a call only after it has checked sender, version, size and
/// format. It calls all members except <see cref="IAsyncDisposable.DisposeAsync"/> on the window thread.
/// </summary>
/// <remarks>
/// <see cref="IAsyncDisposable.DisposeAsync"/> ends the work and completes what must not be interrupted. It must not wait
/// for the window thread: when the user signs out, that thread waits for the module.
/// </remarks>
public interface IShellModule : IAsyncDisposable
{
    /// <summary>For example <c>printing</c>. All methods and events begin with it and a dot.</summary>
    string Name { get; }

    /// <summary>Reported to the page as capabilities. The shell refuses all others.</summary>
    IReadOnlyList<string> Methods { get; }

    /// <summary>Commands of the window; fixed after <see cref="StartAsync"/>.</summary>
    IReadOnlyList<ShellCommand> Commands { get; }

    ShellModuleState State { get; }

    /// <summary><see cref="State"/> has changed. May be raised on any thread.</summary>
    event Action? StateChanged;

    Task StartAsync(IShellHost host, CancellationToken ct);

    /// <param name="data">Read it with <see cref="BridgeData.Read{T}"/>.</param>
    /// <param name="ct">Cancelled as soon as the page is left.</param>
    /// <returns>Answer for the page.</returns>
    /// <exception cref="BridgeException">Error code for the page. Every other exception becomes <see cref="BridgeError.Failed"/>.</exception>
    Task<object?> InvokeAsync(string method, JsonElement data, CancellationToken ct);

    /// <summary>The user wants to change to another server. The module gives up what belongs to the former one.</summary>
    /// <returns><c>false</c>: the user has changed their mind.</returns>
    Task<bool> ServerChangingAsync(Uri newServer, CancellationToken ct);

    /// <summary>The user wants to quit. Not called when the user signs out or the computer shuts down.</summary>
    /// <returns><c>false</c>: the user wants to stay.</returns>
    Task<bool> PrepareExitAsync(CancellationToken ct);
}

/// <summary>What a module gets from the shell. All members may be used on any thread.</summary>
public interface IShellHost
{
    ShellOptions Options { get; }

    /// <summary>Address the user has agreed to, even if it is not encrypted.</summary>
    Uri Server { get; }

    /// <summary>Folder of this module alone.</summary>
    string DataDirectory { get; }

    /// <summary>Reports an event to the page. It carries no data, and it arrives only if the page is connected.</summary>
    void Raise(string eventName);

    /// <summary>Asks in a dialog of the operating system, which the page can neither imitate nor answer.</summary>
    /// <param name="action">Label of the button that agrees.</param>
    /// <exception cref="OperationCanceledException">Meanwhile <paramref name="ct"/> was cancelled; the answer does not count.</exception>
    Task<bool> ConfirmAsync(string title, string text, string action, CancellationToken ct);

    /// <summary>Runs something later on the window thread.</summary>
    void Post(Action action);
}

/// <param name="Text">For the status line; <c>null</c>: nothing to say.</param>
/// <param name="Detail">Explanation for the user.</param>
/// <param name="KeepRunning">The program is to go on working when its window is closed.</param>
public sealed record ShellModuleState(string? Text = null, string? Detail = null, bool KeepRunning = false);

/// <param name="Run">Called on the window thread.</param>
public sealed record ShellCommand(string Text, string? Description, Action Run);

/// <summary>Modules of the application.</summary>
public sealed class ShellModules
{
    private readonly List<IShellModule> _modules = [];

    internal ShellModules(ShellOptions options) => Options = options;

    public ShellOptions Options { get; }

    internal IReadOnlyList<IShellModule> All => _modules;

    public ShellModules Add(IShellModule module)
    {
        if (module.Name.Length == 0 || _modules.Any(m => m.Name == module.Name))
            throw new ArgumentException($"There is already a module '{module.Name}', or the name is empty.", nameof(module));
        if (module.Methods.FirstOrDefault(m => !m.StartsWith(module.Name + ".", StringComparison.Ordinal)) is { } wrong)
            throw new ArgumentException($"The method '{wrong}' has to begin with '{module.Name}.'.", nameof(module));

        _modules.Add(module);
        return this;
    }
}
