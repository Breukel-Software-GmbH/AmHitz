using System.Reflection;
using AmHitz.Client;

namespace AmHitz.Shell;

/// <summary>Settings of the application. The icon comes from the program itself.</summary>
public sealed record ShellOptions
{
    /// <summary>
    /// Unique and permanent, for example <c>com.example.app</c>. It separates applications on the same computer: single
    /// instance, data folder and keychain entry derive from it.
    /// </summary>
    public required string AppId { get; init; }

    /// <summary>Name shown to the user.</summary>
    public required string AppName { get; init; }

    /// <summary>Default: version of the running program.</summary>
    public string AppVersion { get; init; } =
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    /// <summary>Address of the web application. <c>null</c>: the user chooses it at the first start and can change it.</summary>
    public Uri? Server { get; init; }

    /// <summary>Allows a fixed address without HTTPS. An address typed by the user needs a confirmation instead.</summary>
    public bool AllowHttp { get; init; }

    /// <summary>Default: folder <see cref="AppId"/> in the local application data of the user.</summary>
    public string? DataDirectory { get; init; }

    /// <summary>Whether the page may open the print dialog of the browser (<c>window.print</c>, Ctrl+P).</summary>
    public bool AllowPagePrinting { get; init; } = true;

    /// <summary>Checks the settings and completes them.</summary>
    /// <exception cref="ArgumentException">The developer has to correct the settings.</exception>
    internal ShellOptions Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(AppName);
        var directory = new ClientOptions { AppId = AppId, AppName = AppName, DataDirectory = DataDirectory }.GetDataDirectory();
        if (Server is null)
            return this with { DataDirectory = Path.GetFullPath(directory) };

        if (!ServerAddress.TryParse(Server.ToString(), out var server))
            throw new ArgumentException("The address of the server is invalid.", nameof(Server));
        if (!AllowHttp && !ServerAddress.IsProtected(server))
            throw new ArgumentException($"A fixed address needs HTTPS unless {nameof(AllowHttp)} is set.", nameof(Server));
        return this with { DataDirectory = Path.GetFullPath(directory), Server = server };
    }
}
