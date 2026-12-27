using System.Security.Cryptography;
using System.Text;

namespace AmHitz.Client.Mac;

/// <summary>
/// Encrypts with a key that lies in the login keychain of the user. Another program gets it only if the user allows this
/// when macOS asks.
/// </summary>
/// <param name="itemName">Name of the item in the keychain, unique for the application.</param>
public sealed class KeychainTokenProtector(string itemName) : ITokenProtector
{
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private static readonly byte[] Purpose = "AmHitz.Client.DeviceToken"u8.ToArray();

    /// <summary>The result consists of nonce, tag and encrypted text.</summary>
    public string Protect(string token)
    {
        var plain = Encoding.UTF8.GetBytes(token);
        var result = new byte[NonceLength + TagLength + plain.Length];
        var nonce = result.AsSpan(0, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(GetKey(create: true), TagLength);
        aes.Encrypt(nonce, plain, result.AsSpan(NonceLength + TagLength), result.AsSpan(NonceLength, TagLength), Purpose);
        return Convert.ToBase64String(result);
    }

    public string Unprotect(string value)
    {
        var data = Convert.FromBase64String(value);
        if (data.Length < NonceLength + TagLength)
            throw new CryptographicException(ClientText.Get("ProtectedDataIncomplete"));

        var plain = new byte[data.Length - NonceLength - TagLength];
        using var aes = new AesGcm(GetKey(create: false), TagLength);
        aes.Decrypt(data.AsSpan(0, NonceLength), data.AsSpan(NonceLength + TagLength), data.AsSpan(NonceLength, TagLength), plain, Purpose);
        return Encoding.UTF8.GetString(plain);
    }

    private byte[] GetKey(bool create)
    {
        try
        {
            if (Keychain.Read(itemName) is { Length: KeyLength } existing)
                return existing;
        }
        catch (CryptographicException) when (create)
        {
            // An earlier version of the program has created it and the user does not release it. What it protects is
            // just being replaced by the new token, so a new key is enough.
        }

        if (!create)
            throw new CryptographicException(ClientText.Get("KeyMissing"));

        var key = RandomNumberGenerator.GetBytes(KeyLength);
        Keychain.Write(itemName, key);
        return key;
    }
}
