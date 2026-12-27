using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AmHitz.Client.Mac;

/// <summary>Password items in the keychain of the signed-in user, one for each name.</summary>
internal static unsafe partial class Keychain
{
    private const string Framework = "/System/Library/Frameworks/Security.framework/Security";
    private const int NotFound = -25300;

    private static readonly nint Library = NativeLibrary.Load(Framework);

    /// <returns><c>null</c> if the item does not exist.</returns>
    /// <exception cref="CryptographicException">The keychain is locked or the user has refused access.</exception>
    public static byte[]? Read(string name)
    {
        using var query = CreateItem(name);
        query.Set(Constant("kSecReturnData"), CoreFoundation.True);
        var status = SecItemCopyMatching(query.Pointer, out var data);
        if (status == NotFound)
            return null;

        Check(status);
        try
        {
            return CoreFoundation.GetBytes(data);
        }
        finally
        {
            CoreFoundation.CFRelease(data);
        }
    }

    /// <summary>Creates the item and replaces an existing one.</summary>
    /// <exception cref="CryptographicException">The keychain is locked or the user has refused access.</exception>
    public static void Write(string name, ReadOnlySpan<byte> value)
    {
        Delete(name);
        using var item = CreateItem(name);
        item.Set(Constant("kSecValueData"), value);
        Check(SecItemAdd(item.Pointer, 0));
    }

    /// <exception cref="CryptographicException">The keychain is locked or the user has refused access.</exception>
    public static void Delete(string name)
    {
        using var query = CreateItem(name);
        var status = SecItemDelete(query.Pointer);
        if (status != NotFound)
            Check(status);
    }

    private static CoreFoundation.Dictionary CreateItem(string name)
    {
        var item = new CoreFoundation.Dictionary();
        item.Set(Constant("kSecClass"), Constant("kSecClassGenericPassword"));
        item.Set(Constant("kSecAttrService"), name);
        item.Set(Constant("kSecAttrAccount"), Environment.UserName);
        return item;
    }

    private static void Check(int status)
    {
        if (status == 0)
            return;

        var text = SecCopyErrorMessageString(status, 0);
        try
        {
            throw new CryptographicException($"Keychain: {(text == 0 ? status : CoreFoundation.GetText(text))}");
        }
        finally
        {
            if (text != 0)
                CoreFoundation.CFRelease(text);
        }
    }

    /// <summary>The library provides its names as variables that point to a string.</summary>
    private static nint Constant(string name) => *(nint*)NativeLibrary.GetExport(Library, name);

    [LibraryImport(Framework)]
    private static partial int SecItemAdd(nint attributes, nint result);

    [LibraryImport(Framework)]
    private static partial int SecItemCopyMatching(nint query, out nint result);

    [LibraryImport(Framework)]
    private static partial int SecItemDelete(nint query);

    [LibraryImport(Framework)]
    private static partial nint SecCopyErrorMessageString(int status, nint reserved);
}
