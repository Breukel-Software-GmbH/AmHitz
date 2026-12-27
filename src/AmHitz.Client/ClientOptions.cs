using System.Reflection;

namespace AmHitz.Client;

public sealed record ClientOptions
{
    /// <summary>Unique and permanent, for example <c>com.example.app</c>. It is also the name of the default data folder.</summary>
    public required string AppId { get; init; }

    /// <summary>Name shown to the user.</summary>
    public required string AppName { get; init; }

    /// <summary>Version reported to the server. Default: version of the running program.</summary>
    public string AppVersion { get; init; } =
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    /// <summary>Default: folder <see cref="AppId"/> in the local application data of the user.</summary>
    public string? DataDirectory { get; init; }

    /// <summary>Fixed address of the server. <c>null</c>: the user chooses it when pairing.</summary>
    public Uri? Server { get; init; }

    /// <summary>Allows a fixed address without HTTPS. Token and documents can then be read in the network.</summary>
    public bool AllowHttp { get; init; }

    internal string GetDataDirectory()
    {
        if (DataDirectory is { Length: > 0 } own)
            return own;
        if (AppId.Length == 0 || AppId.Trim('.', ' ') != AppId || AppId.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            throw new ArgumentException($"'{AppId}' cannot be used as the name of a folder.", nameof(AppId));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppId);
    }
}
