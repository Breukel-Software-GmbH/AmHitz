using System.Runtime.InteropServices;
using static AmHitz.Shell.Mac.Native.Cocoa;

namespace AmHitz.Shell.Mac.Native;

/// <summary>Windows and controls of AppKit, as far as the program needs them.</summary>
internal static class Controls
{
    /// <summary>Title bar, close, minimize, resize.</summary>
    private const int WindowStyle = 1 | 2 | 4 | 8;
    private const int Buffered = 2;
    private const int Vertical = 1;
    private const int TruncateTail = 4;

    public static nint CreateWindow(string title, double width, double height, double minWidth, double minHeight)
    {
        var window = ObjectiveC.Send(Class("NSWindow").Send("alloc"), ObjectiveC.Selector("initWithContentRect:styleMask:backing:defer:"),
            new Rect(0, 0, width, height), WindowStyle, Buffered, (byte)0);
        window.Set("setReleasedWhenClosed:", false);
        window.Set("setTitle:", title);
        ObjectiveC.Set(window, ObjectiveC.Selector("setContentMinSize:"), minWidth, minHeight);
        window.Send("center");
        return window;
    }

    public static void ShowInFront(nint window)
    {
        window.Send("makeKeyAndOrderFront:", 0);
        App.Send("activate");
    }

    /// <summary>Label with one line that is truncated rather than widening the window.</summary>
    public static nint CreateLabel(string text, bool bold = false)
    {
        var label = Class("NSTextField").Send("labelWithString:", String(text));
        label.Send("setLineBreakMode:", TruncateTail);
        ObjectiveC.Set(label, ObjectiveC.Selector("setContentCompressionResistancePriority:forOrientation:"), 250f, 0);
        if (bold)
            label.Send("setFont:", ObjectiveC.Send(Class("NSFont"), ObjectiveC.Selector("boldSystemFontOfSize:"), 0d));
        return label;
    }

    public static nint CreateButton(string title, Action action)
        => Class("NSButton").Send("buttonWithTitle:target:action:", String(title), Trigger.For(_ => action()), Trigger.Method);

    /// <summary>Arranges elements side by side or one below the other.</summary>
    public static nint CreateStack(bool vertical, double spacing, params ReadOnlySpan<nint> elements)
    {
        var stack = Class("NSStackView").Send("stackViewWithViews:", List(elements));
        if (vertical)
            stack.Send("setOrientation:", Vertical);
        ObjectiveC.Send(stack, ObjectiveC.Selector("setSpacing:"), spacing);
        return stack;
    }

    /// <summary>Puts an element in a fixed place that grows with the window.</summary>
    /// <param name="resizing">Which margins and sizes change, as <c>NSAutoresizingMaskOptions</c>.</param>
    public static void Place(nint element, nint parent, Rect area, int resizing)
    {
        element.Set("setTranslatesAutoresizingMaskIntoConstraints:", true);
        element.Send("setFrame:", area);
        element.Send("setAutoresizingMask:", resizing);
        parent.Send("addSubview:", element);
    }

    /// <summary>Connects two sizes or edges, for example the width of an element with that of its parent.</summary>
    public static void Connect(nint anchor, nint with, double distance)
        => ObjectiveC.Send(anchor, ObjectiveC.Selector("constraintEqualToAnchor:constant:"), with, distance).Set("setActive:", true);
}

/// <summary>Target of buttons, menu items and lists. It lives as long as the program.</summary>
internal static class Trigger
{
    private static readonly unsafe nint Type = Callback.CreateClass("AmHitzTrigger",
        ("trigger:", "v@:@", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Triggered));

    public static nint Method { get; } = ObjectiveC.Selector("trigger:");

    /// <param name="action">Gets the element that was used.</param>
    public static nint For(Action<nint> action) => Callback.CreateObject(Type, action);

    [UnmanagedCallersOnly]
    private static void Triggered(nint self, nint method, nint sender) => Callback.Get<Action<nint>>(self)(sender);
}

/// <summary>Table whose cells are any elements. It lives as long as the program.</summary>
internal sealed class Table
{
    private static readonly unsafe nint Type = Callback.CreateClass("AmHitzTable",
        ("numberOfRowsInTableView:", "q@:@", (nint)(delegate* unmanaged<nint, nint, nint, nint>)&CountRows),
        ("tableView:viewForTableColumn:row:", "@@:@@q", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint>)&CreateCell));

    private readonly nint _table;
    private readonly Func<int> _rows;
    private readonly Func<int, int, nint> _cell;

    /// <param name="cell">Returns the element for row and column.</param>
    public Table(string label, double rowHeight, (string Title, double Width)[] columns, Func<int> rows, Func<int, int, nint> cell)
    {
        _rows = rows;
        _cell = cell;
        _table = New("NSTableView");
        _table.Set("setAccessibilityLabel:", label);
        _table.Set("setUsesAlternatingRowBackgroundColors:", true);
        _table.Set("setAllowsColumnReordering:", false);
        ObjectiveC.Send(_table, ObjectiveC.Selector("setRowHeight:"), rowHeight);
        for (var i = 0; i < columns.Length; i++)
        {
            var column = Class("NSTableColumn").Send("alloc").Send("initWithIdentifier:", String($"{i}"));
            column.Set("setTitle:", columns[i].Title);
            ObjectiveC.Send(column, ObjectiveC.Selector("setWidth:"), columns[i].Width);
            _table.Send("addTableColumn:", column);
            column.Send("release");
        }

        var receiver = Callback.CreateObject(Type, this);
        _table.Send("setDataSource:", receiver);
        _table.Send("setDelegate:", receiver);

        View = New("NSScrollView");
        View.Set("setHasVerticalScroller:", true);
        View.Send("setBorderType:", 1);
        View.Send("setDocumentView:", _table);
    }

    public nint View { get; }

    public void Redraw() => _table.Send("reloadData");

    [UnmanagedCallersOnly]
    private static nint CountRows(nint self, nint method, nint table) => Callback.Get<Table>(self)._rows();

    [UnmanagedCallersOnly]
    private static nint CreateCell(nint self, nint method, nint table, nint column, nint row)
        => Callback.Get<Table>(self)._cell((int)row, int.Parse(column.Send("identifier").Text()));
}
