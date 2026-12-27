using System.Runtime.InteropServices;

namespace AmHitz.Client.Mac;

/// <summary>Calls to the classes of macOS. <c>BOOL</c> is one byte.</summary>
internal static partial class ObjectiveC
{
    private const string Runtime = "/usr/lib/libobjc.A.dylib";

    /// <summary>Releases at the end everything the classes of macOS have marked for a later release in the meantime.</summary>
    public readonly struct AutoreleasePool() : IDisposable
    {
        private readonly nint _pool = objc_autoreleasePoolPush();

        public void Dispose() => objc_autoreleasePoolPop(_pool);
    }

    [LibraryImport(Runtime, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint Class(string name);

    [LibraryImport(Runtime, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint Selector(string name);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial nint Send(nint target, nint selector);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial nint Send(nint target, nint selector, nint value);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial nint Send(nint target, nint selector, nint value1, nint value2);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial byte Ask(nint target, nint selector);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial void Set(nint target, nint selector, byte value);

    [LibraryImport(Runtime)]
    private static partial nint objc_autoreleasePoolPush();

    [LibraryImport(Runtime)]
    private static partial void objc_autoreleasePoolPop(nint pool);
}
