using System.Security.Cryptography;
using System.Text;

namespace AmHitz.Client.Windows;

/// <summary>Data protection API of Windows, bound to the signed-in user account.</summary>
public sealed class DpapiTokenProtector : ITokenProtector
{
    private static readonly byte[] Purpose = "AmHitz.Client.DeviceToken"u8.ToArray();

    public string Protect(string token)
        => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Purpose, DataProtectionScope.CurrentUser));

    public string Unprotect(string value)
        => Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), Purpose, DataProtectionScope.CurrentUser));
}
