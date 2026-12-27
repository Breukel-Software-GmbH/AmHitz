using AmHitz.Shell.Internal;
using AmHitz.Shell.Mac.Native;
using static AmHitz.Shell.Mac.Native.Cocoa;

namespace AmHitz.Shell.Mac;

/// <summary>Dialogs of the program. With a window they are attached to it; without one (0) they stand alone.</summary>
internal sealed class MacDialogs(Func<nint> window) : IShellDialogs
{
    private const int FirstButton = 1000;
    private const int Warning = 0;
    private const int Information = 1;

    public Task<bool> ConfirmAsync(string title, string text, string action) => ConfirmAsync(title, text, action, isDefault: false);

    /// <param name="isDefault">Whether Enter agrees. The user might be typing when the question appears.</param>
    public Task<bool> ConfirmAsync(string title, string text, string action, bool isDefault)
    {
        var dialog = Create(title, text, Information);
        var agree = dialog.Send("addButtonWithTitle:", String(action));
        AddCancel(dialog);
        if (!isDefault)
            agree.Set("setKeyEquivalent:", "");
        return ShowAsync(dialog);
    }

    public Task ShowMessageAsync(string title, string text)
    {
        var dialog = Create(title, text, Warning);
        dialog.Send("addButtonWithTitle:", String("OK"));
        return ShowAsync(dialog);
    }

    public async Task<string?> AskTextAsync(string title, string hint, string value, string action)
        => (await AskAsync(title, hint, value, action))?.Trim();

    /// <summary>As <see cref="AskTextAsync"/>, but leaves the input as it is.</summary>
    public async Task<string?> AskAsync(string title, string hint, string value, string action)
    {
        var dialog = Create(title, hint, Information);
        dialog.Send("addButtonWithTitle:", String(action));
        AddCancel(dialog);

        var field = Class("NSTextField").Send("alloc").Send("initWithFrame:", new Rect(0, 0, 320, 24));
        field.Set("setStringValue:", value);
        field.Set("setAccessibilityLabel:", title);
        field.Send("cell").Set("setUsesSingleLineMode:", true);
        dialog.Send("setAccessoryView:", field);
        dialog.Send("window").Send("setInitialFirstResponder:", field);

        var text = await ShowAsync(dialog) ? field.Send("stringValue").Text() : null;
        field.Send("release");
        return text;
    }

    private static nint Create(string title, string text, int style)
    {
        var dialog = New("NSAlert");
        dialog.Send("setAlertStyle:", style);
        dialog.Set("setMessageText:", title);
        dialog.Set("setInformativeText:", text);
        return dialog;
    }

    private static void AddCancel(nint dialog)
        => dialog.Send("addButtonWithTitle:", String(ShellText.Get("Cancel"))).Set("setKeyEquivalent:", "\u001b");

    /// <returns>Whether the first button was chosen.</returns>
    private async Task<bool> ShowAsync(nint dialog)
    {
        var parent = window();
        var answer = parent == 0
            ? dialog.Send("runModal")
            : await Callback.WaitAsync(block => dialog.Send("beginSheetModalForWindow:completionHandler:", parent, block), (value, _) => value);
        dialog.Send("release");
        return answer == FirstButton;
    }
}
