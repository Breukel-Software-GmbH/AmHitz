namespace AmHitz.Shell.Internal;

internal enum NavigationTarget
{
    /// <summary>Is shown in the shell.</summary>
    Here,
    DefaultBrowser,
    Nowhere,
}

/// <summary>
/// Which addresses belong to the application. Allowed is exactly one origin: scheme, host and port of the server.
/// Everything else is not shown in the shell and does not reach the bridge.
/// </summary>
internal sealed class OriginBoundary(Uri server)
{
    /// <summary>Is shown but belongs to no origin and therefore does not reach the bridge.</summary>
    public const string BlankPage = "about:blank";

    public Uri Server { get; } = server;

    /// <summary>As <c>location.origin</c> reports it.</summary>
    public string Origin { get; } =
        $"{server.Scheme}://{(server.HostNameType == UriHostNameType.IPv6 ? server.Host : server.IdnHost)}{(server.IsDefaultPort ? "" : $":{server.Port}")}";

    public bool IsAllowed(string? address)
        => Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && uri.Scheme == Server.Scheme
            && string.Equals(uri.IdnHost, Server.IdnHost, StringComparison.OrdinalIgnoreCase)
            && uri.Port == Server.Port
            && uri.UserInfo.Length == 0;

    public NavigationTarget GetTarget(string? address)
    {
        if (IsAllowed(address) || address == BlankPage)
            return NavigationTarget.Here;

        // Other schemes could open programs or local files.
        return Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeMailto)
                ? NavigationTarget.DefaultBrowser
                : NavigationTarget.Nowhere;
    }
}
