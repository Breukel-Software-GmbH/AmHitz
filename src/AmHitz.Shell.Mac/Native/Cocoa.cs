using System.Runtime.InteropServices;

namespace AmHitz.Shell.Mac.Native;

/// <summary>Short notation for AppKit and WebKit. All calls belong on the main thread.</summary>
internal static unsafe class Cocoa
{
    static Cocoa()
    {
        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        NativeLibrary.Load("/System/Library/Frameworks/WebKit.framework/WebKit");
    }

    public static nint App => Class("NSApplication").Send("sharedApplication");

    public static nint Class(string name) => ObjectiveC.Class(name);

    public static nint New(string name) => Class(name).Send("alloc").Send("init");

    public static nint Send(this nint target, string method) => ObjectiveC.Send(target, ObjectiveC.Selector(method));

    public static nint Send(this nint target, string method, nint value) => ObjectiveC.Send(target, ObjectiveC.Selector(method), value);

    public static nint Send(this nint target, string method, nint value1, nint value2)
        => ObjectiveC.Send(target, ObjectiveC.Selector(method), value1, value2);

    public static nint Send(this nint target, string method, nint value1, nint value2, nint value3)
        => ObjectiveC.Send(target, ObjectiveC.Selector(method), value1, value2, value3);

    public static nint Send(this nint target, string method, nint value1, nint value2, nint value3, nint value4)
        => ObjectiveC.Send(target, ObjectiveC.Selector(method), value1, value2, value3, value4);

    public static nint Send(this nint target, string method, Rect area) => ObjectiveC.Send(target, ObjectiveC.Selector(method), area);

    public static bool Ask(this nint target, string method) => ObjectiveC.Ask(target, ObjectiveC.Selector(method)) != 0;

    public static bool Ask(this nint target, string method, nint value) => ObjectiveC.Ask(target, ObjectiveC.Selector(method), value) != 0;

    public static void Set(this nint target, string method, bool value)
        => ObjectiveC.Set(target, ObjectiveC.Selector(method), value ? (byte)1 : (byte)0);

    public static void Set(this nint target, string method, string value) => target.Send(method, String(value));

    public static Rect GetArea(this nint target, string method) => ObjectiveC.GetArea(target, ObjectiveC.Selector(method));

    /// <summary><c>NSString</c> that macOS releases on its own.</summary>
    public static nint String(string text)
    {
        fixed (char* characters = text)
            return Class("NSString").Send("stringWithCharacters:length:", (nint)characters, text.Length);
    }

    /// <summary>Content of an <c>NSString</c>; empty if it is missing.</summary>
    public static string Text(this nint value) => value == 0 ? "" : Marshal.PtrToStringUTF8(value.Send("UTF8String")) ?? "";

    /// <summary>Address of an <c>NSURL</c>; empty if it is missing.</summary>
    public static string Address(this nint url) => url == 0 ? "" : url.Send("absoluteString").Text();

    public static nint Url(string address) => Class("NSURL").Send("URLWithString:", String(address));

    public static nint FileUrl(string path) => Class("NSURL").Send("fileURLWithPath:", String(path));

    /// <summary><c>NSArray</c> that macOS releases on its own.</summary>
    public static nint List(params ReadOnlySpan<nint> items)
    {
        fixed (nint* start = items)
            return Class("NSArray").Send("arrayWithObjects:count:", (nint)start, items.Length);
    }
}
