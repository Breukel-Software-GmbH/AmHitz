using System.Globalization;
using AmHitz.Client;
using AmHitz.Shell.Internal;
using AmHitz.Shell.Mac.Native;
using AmHitz.Shell.Printing;
using static AmHitz.Shell.Mac.Native.Cocoa;

namespace AmHitz.Shell.Mac.Printing;

/// <summary>Printing without the web page: connection, pairing with a code, sharing and jobs.</summary>
internal sealed class PrintWindow : IPrintWindow
{
    private const double Margin = 16;

    private static readonly PrinterSharing[] Sharings = [PrinterSharing.None, PrinterSharing.Owner, PrinterSharing.Group];

    private readonly PrintModule _module;
    private readonly MacDialogs _dialogs;
    private readonly nint _connection = Class("NSTextField").Send("wrappingLabelWithString:", String(""));
    private readonly nint _unpair;
    private readonly nint _reconnect;
    private readonly nint _sharingChosen;
    private readonly Table _printerTable;
    private readonly Table _jobTable;

    private IReadOnlyList<PrinterShare> _printers = [];
    private IReadOnlyList<LocalJob> _jobs = [];

    public PrintWindow(PrintModule module)
    {
        _module = module;
        _dialogs = new MacDialogs(() => Window);
        Window = Controls.CreateWindow(ShellText.Get("Print_Title", module.Options.AppName), 760, 620, 560, 460);

        _unpair = Controls.CreateButton(ShellText.Get("Print_UnpairAction"), async () => await _module.UnpairAsync(_dialogs));
        _reconnect = Controls.CreateButton(ShellText.Get("Print_Reconnect"), () => _module.Client.Wake());
        _sharingChosen = Trigger.For(async choice =>
            await _module.SetSharingAsync(_dialogs, _printers[(int)choice.Send("tag")].Name, Sharings[choice.Send("indexOfSelectedItem")]));
        _printerTable = new Table(ShellText.Get("Column_Printer"), 30,
            [(ShellText.Get("Column_Printer"), 400), (ShellText.Get("Column_Sharing"), 280)], () => _printers.Count, CreatePrinterCell);
        _jobTable = new Table(ShellText.Get("Print_Jobs"), 20,
            [(ShellText.Get("Column_Time"), 110), (ShellText.Get("Column_Job"), 220), (ShellText.Get("Column_Printer"), 170), (ShellText.Get("Column_Status"), 190)],
            () => _jobs.Count, CreateJobCell);

        var content = Controls.CreateStack(vertical: true, 10,
            _connection,
            Controls.CreateStack(vertical: false, 8,
                Controls.CreateButton(ShellText.Get("Print_PairButton"), async () => await _module.PairAsync(_dialogs)), _unpair, _reconnect),
            Controls.CreateLabel(ShellText.Get("Print_Who"), bold: true),
            _printerTable.View,
            Controls.CreateLabel(ShellText.Get("Print_Jobs"), bold: true),
            _jobTable.View);
        const int Leading = 5;
        content.Send("setAlignment:", Leading);
        content.Send("setEdgeInsets:", new Rect(Margin, Margin, Margin, Margin));
        Window.Send("setContentView:", content);
        foreach (var wide in (nint[])[_connection, _printerTable.View, _jobTable.View])
            Controls.Connect(wide.Send("widthAnchor"), content.Send("widthAnchor"), -2 * Margin);
        Controls.Connect(_jobTable.View.Send("heightAnchor"), _printerTable.View.Send("heightAnchor"), 0);
        Redraw();
    }

    public nint Window { get; }

    public void Show() => Controls.ShowInFront(Window);

    public void Close() => Window.Send("orderOut:", 0);

    public void Redraw()
    {
        _connection.Set("setStringValue:", _module.DescribeConnection());
        _unpair.Set("setEnabled:", _module.Client.Pairing is not null);
        _reconnect.Set("setEnabled:", _module.CanReconnect);

        // A list that is just open stays open as long as nothing changes about the printers.
        var printers = _module.Client.GetPrinters().OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (!_printers.SequenceEqual(printers))
        {
            _printers = printers;
            _printerTable.Redraw();
        }

        _jobs = _module.Client.Jobs;
        _jobTable.Redraw();
    }

    private nint CreatePrinterCell(int row, int column)
    {
        var printer = _printers[row];
        if (column == 0)
            return Controls.CreateStack(vertical: false, 0, Controls.CreateLabel(printer.Name));

        var choice = New("NSPopUpButton").Send("autorelease");
        foreach (var sharing in Sharings)
            choice.Send("addItemWithTitle:", String(AmHitzText.Describe(sharing)));
        choice.Send("selectItemAtIndex:", Array.IndexOf(Sharings, printer.Sharing));
        choice.Set("setAccessibilityLabel:", ShellText.Get("Print_SharingFor", printer.Name));
        choice.Send("setTag:", row);
        choice.Send("setTarget:", _sharingChosen);
        choice.Send("setAction:", Trigger.Method);
        return choice;
    }

    private nint CreateJobCell(int row, int column)
    {
        var job = _jobs[row];
        var text = column switch
        {
            0 => job.ReceivedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            1 => job.Title,
            2 => job.Printer,
            _ => ClientText.Describe(job.Status) + (job.Message is null ? "" : ": " + job.Message),
        };
        var cell = Controls.CreateLabel(text);
        cell.Set("setToolTip:", text);
        return cell;
    }
}
