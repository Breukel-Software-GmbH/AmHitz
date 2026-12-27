using AmHitz.Client;

namespace AmHitz.Shell.Internal;

/// <summary>Dialogs of the operating system.</summary>
internal interface IShellDialogs
{
    /// <param name="action">Label of the button that agrees. Enter does not press it: the user might be typing.</param>
    Task<bool> ConfirmAsync(string title, string text, string action);

    Task ShowMessageAsync(string title, string text);

    /// <returns><c>null</c> after cancelling.</returns>
    Task<string?> AskTextAsync(string title, string hint, string value, string action);
}

internal static class ServerPrompt
{
    /// <summary>Asks until the address is valid and the user has agreed to a connection without HTTPS.</summary>
    /// <returns><c>null</c> after cancelling.</returns>
    public static async Task<Uri?> AskAsync(IShellDialogs dialogs, string appName, Uri? current)
    {
        var input = current?.ToString() ?? "";
        while (await dialogs.AskTextAsync(ShellText.Get("Server_Title", appName), ShellText.Get("Server_Hint"), input, ShellText.Get("Server_Connect")) is { } text)
        {
            input = text;
            if (!ServerAddress.TryParse(text, out var address))
                await dialogs.ShowMessageAsync(ShellText.Get("Server_Invalid"), ShellText.Get("Server_Hint"));
            else if (ServerAddress.IsProtected(address)
                || await dialogs.ConfirmAsync(ShellText.Get("Server_NotEncrypted"), ShellText.Get("Server_NotEncryptedText", address), ShellText.Get("Server_ConnectAnyway")))
                return address;
        }

        return null;
    }
}
