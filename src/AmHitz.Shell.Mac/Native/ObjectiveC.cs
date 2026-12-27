using System.Runtime.InteropServices;

namespace AmHitz.Shell.Mac.Native;

/// <summary>Layout of <c>CGRect</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Rect(double X, double Y, double Width, double Height);

/// <summary>
/// Calls to the classes of macOS. <c>BOOL</c> is one byte. Structures are passed as Apple silicon expects them; on Intel
/// they would need other functions.
/// </summary>
internal static partial class ObjectiveC
{
    private const string Runtime = "/usr/lib/libobjc.A.dylib";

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
    public static partial nint Send(nint target, nint selector, nint value1, nint value2, nint value3);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial nint Send(nint target, nint selector, nint value1, nint value2, nint value3, nint value4);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial nint Send(nint target, nint selector, nint value1, nint value2, byte value3);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial nint Send(nint target, nint selector, double value);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial nint Send(nint target, nint selector, nint value1, double value2);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial nint Send(nint target, nint selector, Rect area);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial nint Send(nint target, nint selector, Rect area, nint value);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial nint Send(nint target, nint selector, Rect area, nint value1, nint value2, byte value3);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial byte Ask(nint target, nint selector);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial byte Ask(nint target, nint selector, nint value);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial void Set(nint target, nint selector, byte value);

    /// <summary>Also for <c>CGSize</c>: two floating point numbers arrive in the same way on Apple silicon.</summary>
    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial void Set(nint target, nint selector, double width, double height);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial void Set(nint target, nint selector, float value, nint direction);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial double GetNumber(nint target, nint selector);

    [LibraryImport(Runtime, EntryPoint = "objc_msgSend")]
    public static partial Rect GetArea(nint target, nint selector);
}
