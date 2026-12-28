using AmHitz.Shell.Internal;

namespace AmHitz.Shell.Windows;

/// <summary>All dialogs block until the user answers.</summary>
internal sealed class WindowsDialogs(string appName, Func<IWin32Window?> owner) : IShellDialogs
{
    /// <summary>Whether a dialog is open.</summary>
    public bool IsOpen { get; private set; }

    public bool Confirm(string title, string text, string action)
    {
        var agree = new TaskDialogButton(action);
        return Show(new TaskDialogPage
        {
            Caption = appName,
            Heading = title,
            Text = text,
            AllowCancel = true,
            Buttons = { agree, TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel,
        }) == agree;
    }

    public void ShowMessage(string title, string text)
        => Show(new TaskDialogPage { Caption = appName, Heading = title, Text = text, Icon = TaskDialogIcon.Warning, AllowCancel = true });

    public string? AskText(string title, string hint, string value, string action)
    {
        var parent = owner();
        using var window = new Form
        {
            Text = appName,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowIcon = false,
            ShowInTaskbar = parent is null,
            StartPosition = parent is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(12),
        };
        var field = new TextBox { Text = value, Width = window.LogicalToDeviceUnits(420), AccessibleName = title, AccessibleDescription = hint };
        var ok = new Button { Text = action, AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = ShellText.Get("Cancel"), AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.AddRange([cancel, ok]);
        var content = new TableLayoutPanel { AutoSize = true, ColumnCount = 1 };
        content.Controls.Add(new Label { Text = title, AutoSize = true, UseMnemonic = false, Font = new Font(window.Font, FontStyle.Bold) });
        content.Controls.Add(new Label { Text = hint, AutoSize = true, UseMnemonic = false, ForeColor = SystemColors.GrayText });
        content.Controls.Add(field);
        content.Controls.Add(buttons);
        window.Controls.Add(content);
        window.AcceptButton = ok;
        window.CancelButton = cancel;
        window.ActiveControl = field;
        return Open(() => window.ShowDialog(parent)) == DialogResult.OK ? field.Text.Trim() : null;
    }

    async Task<bool> IShellDialogs.ConfirmAsync(string title, string text, string action) => Confirm(title, text, action);

    async Task IShellDialogs.ShowMessageAsync(string title, string text) => ShowMessage(title, text);

    async Task<string?> IShellDialogs.AskTextAsync(string title, string hint, string value, string action) => AskText(title, hint, value, action);

    private TaskDialogButton Show(TaskDialogPage page)
        => Open(() => owner() is { } parent ? TaskDialog.ShowDialog(parent, page) : TaskDialog.ShowDialog(page));

    private T Open<T>(Func<T> show)
    {
        var before = IsOpen;
        IsOpen = true;
        try
        {
            return show();
        }
        finally
        {
            IsOpen = before;
        }
    }
}
