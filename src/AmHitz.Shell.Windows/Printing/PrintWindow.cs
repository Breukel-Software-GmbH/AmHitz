using System.Globalization;
using AmHitz.Client;
using AmHitz.Shell.Internal;
using AmHitz.Shell.Printing;

namespace AmHitz.Shell.Windows.Printing;

/// <summary>Printing without the web page: connection, pairing with a code, sharing and jobs.</summary>
internal sealed class PrintWindow : Form, IPrintWindow
{
    private static readonly PrinterSharing[] Sharings = [PrinterSharing.None, PrinterSharing.Owner, PrinterSharing.Group];

    private readonly PrintModule _module;
    private readonly WindowsDialogs _dialogs;
    private readonly Label _connection = new() { AutoSize = true, UseMnemonic = false, Margin = new Padding(3, 3, 3, 8) };
    private readonly Button _pair = new() { Text = ShellText.Get("Print_PairButton"), AutoSize = true };
    private readonly Button _unpair = new() { Text = ShellText.Get("Print_UnpairAction"), AutoSize = true };
    private readonly Button _reconnect = new() { Text = ShellText.Get("Print_Reconnect"), AutoSize = true };
    private readonly TableLayoutPanel _printerTable = new() { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
    private readonly ListView _jobTable = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable,
        ShowItemToolTips = true, AccessibleName = ShellText.Get("Print_Jobs"),
    };

    private IReadOnlyList<PrinterShare>? _printers;
    private IReadOnlyList<LocalJob>? _jobs;
    private bool _isDrawing;

    public PrintWindow(PrintModule module)
    {
        _module = module;
        _dialogs = new WindowsDialogs(module.Options.AppName, () => this);
        Text = ShellText.Get("Print_Title", module.Options.AppName);
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = LogicalToDeviceUnits(new Size(760, 620));
        MinimumSize = LogicalToDeviceUnits(new Size(560, 460));
        Padding = new Padding(12);

        _pair.Click += async (_, _) => await _module.PairAsync(_dialogs);
        _unpair.Click += async (_, _) => await _module.UnpairAsync(_dialogs);
        _reconnect.Click += (_, _) => _module.Client.Wake();
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 0, 0, 12) };
        buttons.Controls.AddRange([_pair, _unpair, _reconnect]);

        _printerTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _printerTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (var (column, width) in new[] { ("Column_Time", 110), ("Column_Job", 220), ("Column_Printer", 170), ("Column_Status", 210) })
            _jobTable.Columns.Add(ShellText.Get(column), LogicalToDeviceUnits(width));

        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        content.Controls.Add(_connection);
        content.Controls.Add(buttons);
        content.Controls.Add(CreateHeading(ShellText.Get("Print_Who")));
        content.Controls.Add(new Panel { Dock = DockStyle.Fill, AutoScroll = true, Controls = { _printerTable } });
        content.Controls.Add(CreateHeading(ShellText.Get("Print_Jobs")));
        content.Controls.Add(_jobTable);
        Controls.Add(content);
        FormClosed += (_, _) => _module.ForgetWindow();
        Redraw();
    }

    void IPrintWindow.Show()
    {
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
    }

    public void Redraw()
    {
        _connection.Text = _module.DescribeConnection();
        _unpair.Enabled = _module.Client.Pairing is not null;
        _reconnect.Enabled = _module.CanReconnect;
        DrawPrinters();
        DrawJobs();
    }

    private static Label CreateHeading(string text)
        => new() { Text = text, AutoSize = true, Font = new Font(DefaultFont, FontStyle.Bold), Margin = new Padding(3, 8, 3, 4) };

    private void DrawPrinters()
    {
        // A list that is just open stays open as long as nothing changes about the printers.
        var printers = _module.Client.GetPrinters().OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (_printers?.SequenceEqual(printers) == true)
            return;

        _printers = printers;
        _isDrawing = true;
        _printerTable.SuspendLayout();
        foreach (var former in _printerTable.Controls.Cast<Control>().ToList())
            former.Dispose();
        foreach (var printer in printers)
        {
            var choice = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = LogicalToDeviceUnits(240),
                AccessibleName = ShellText.Get("Print_SharingFor", printer.Name),
            };
            choice.Items.AddRange([.. Sharings.Select(AmHitzText.Describe)]);
            choice.SelectedIndex = Array.IndexOf(Sharings, printer.Sharing);
            choice.SelectedIndexChanged += async (_, _) =>
            {
                if (!_isDrawing)
                    await _module.SetSharingAsync(_dialogs, printer.Name, Sharings[choice.SelectedIndex]);
            };
            _printerTable.Controls.Add(new Label { Text = printer.Name, AutoSize = true, Anchor = AnchorStyles.Left, UseMnemonic = false });
            _printerTable.Controls.Add(choice);
        }

        if (printers.Count == 0)
            _printerTable.Controls.Add(new Label { Text = ShellText.Get("Print_NoPrinter"), AutoSize = true });
        _printerTable.ResumeLayout();
        _isDrawing = false;
    }

    private void DrawJobs()
    {
        var jobs = _module.Client.Jobs;
        if (_jobs?.SequenceEqual(jobs) == true)
            return;

        _jobs = jobs;
        _jobTable.BeginUpdate();
        _jobTable.Items.Clear();
        foreach (var job in jobs)
        {
            var status = ClientText.Describe(job.Status) + (job.Message is null ? "" : ": " + job.Message);
            _jobTable.Items.Add(new ListViewItem(
                [job.ReceivedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), job.Title, job.Printer, status]) { ToolTipText = status });
        }

        _jobTable.EndUpdate();
    }
}
