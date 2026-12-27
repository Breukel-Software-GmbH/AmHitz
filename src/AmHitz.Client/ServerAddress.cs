using System.Diagnostics.CodeAnalysis;

namespace AmHitz.Client;

/// <summary>Address of the server as a user enters it.</summary>
public static class ServerAddress
{
    /// <summary>Without a scheme, HTTPS applies. Credentials are refused; query and fragment do not belong to the address.</summary>
    public static bool TryParse(string? input, [NotNullWhen(true)] out Uri? address)
    {
        address = null;
        var text = input?.Trim() ?? string.Empty;
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp
            || parsed.Host.Length == 0 || parsed.UserInfo.Length > 0)
        {
            return false;
        }

        address = new Uri(parsed.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
        return true;
    }

    /// <summary>Encrypted or on the same computer.</summary>
    public static bool IsProtected(Uri address) => address.Scheme == Uri.UriSchemeHttps || address.IsLoopback;
}
