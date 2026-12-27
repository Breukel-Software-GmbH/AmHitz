using System.Security.Cryptography;
using System.Text;

namespace AmHitz.Server.Internal;

/// <summary>Random tokens and pairing codes. Only their hash is ever stored.</summary>
internal static class Tokens
{
    // Without characters that are easily confused (0/O, 1/I/L).
    private const string CodeCharacters = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public static string Create() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public static string CreateCode()
    {
        var characters = RandomNumberGenerator.GetString(CodeCharacters, 8);
        return $"{characters[..4]}-{characters[4..]}";
    }

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string HashCode(string code)
        => Hash(new string(code.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray()));
}
