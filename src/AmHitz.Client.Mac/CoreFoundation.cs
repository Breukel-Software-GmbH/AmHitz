using System.Runtime.InteropServices;

namespace AmHitz.Client.Mac;

/// <summary>Structure of <c>CGRect</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct CGRect(double X, double Y, double Width, double Height);

/// <summary>The data types with which the libraries of macOS exchange values.</summary>
internal static unsafe partial class CoreFoundation
{
    private const string Framework = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint Utf8 = 0x08000100;

    private static readonly nint Library = NativeLibrary.Load(Framework);

    public static nint True => *(nint*)NativeLibrary.GetExport(Library, "kCFBooleanTrue");

    public static byte[] GetBytes(nint data) => new ReadOnlySpan<byte>(CFDataGetBytePtr(data), checked((int)CFDataGetLength(data))).ToArray();

    public static string GetText(nint text)
    {
        var buffer = stackalloc byte[1024];
        return CFStringGetCString(text, buffer, 1024, Utf8) != 0 ? Marshal.PtrToStringUTF8((nint)buffer)! : string.Empty;
    }

    /// <summary>Data that stays valid until it is released.</summary>
    public static nint CreateData(ReadOnlySpan<byte> value)
    {
        fixed (byte* start = value)
            return CFDataCreate(0, start, value.Length);
    }

    /// <summary>Mutable <c>CFDictionary</c>. It retains its values itself.</summary>
    public sealed class Dictionary : IDisposable
    {
        public nint Pointer { get; } = CFDictionaryCreateMutable(0, 0,
            NativeLibrary.GetExport(Library, "kCFTypeDictionaryKeyCallBacks"),
            NativeLibrary.GetExport(Library, "kCFTypeDictionaryValueCallBacks"));

        public void Set(nint name, nint value) => CFDictionarySetValue(Pointer, name, value);

        public void Set(nint name, string value) => SetAndRelease(name, CFStringCreateWithCharacters(0, value, value.Length));

        public void Set(nint name, ReadOnlySpan<byte> value) => SetAndRelease(name, CreateData(value));

        public void Dispose() => CFRelease(Pointer);

        private void SetAndRelease(nint name, nint value)
        {
            Set(name, value);
            CFRelease(value);
        }
    }

    [LibraryImport(Framework)]
    public static partial void CFRelease(nint value);

    [LibraryImport(Framework)]
    public static partial nint CFDataCreateMutable(nint allocator, nint capacity);

    [LibraryImport(Framework)]
    private static partial nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keyCallBacks, nint valueCallBacks);

    [LibraryImport(Framework)]
    private static partial void CFDictionarySetValue(nint dictionary, nint key, nint value);

    [LibraryImport(Framework, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CFStringCreateWithCharacters(nint allocator, string characters, nint length);

    [LibraryImport(Framework)]
    private static partial byte CFStringGetCString(nint text, byte* buffer, nint size, uint encoding);

    [LibraryImport(Framework)]
    private static partial nint CFDataCreate(nint allocator, byte* bytes, nint length);

    [LibraryImport(Framework)]
    private static partial byte* CFDataGetBytePtr(nint data);

    [LibraryImport(Framework)]
    private static partial nint CFDataGetLength(nint data);
}
