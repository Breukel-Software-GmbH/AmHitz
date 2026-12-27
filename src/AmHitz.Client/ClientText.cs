using System.Globalization;
using System.Resources;

namespace AmHitz.Client;

/// <summary>Texts of the print client in the current UI language, English or German.</summary>
public static class ClientText
{
    private static readonly ResourceManager Texts = new("AmHitz.Client.Texts", typeof(ClientText).Assembly);

    public static string Describe(ConnectionStatus status) => Get($"Connection_{status}");

    /// <summary>"Printed" does not occur: the client only knows that the print system has the document.</summary>
    public static string Describe(LocalJobStatus status) => Get($"Job_{status}");

    internal static string Get(string name) => Texts.GetString(name, CultureInfo.CurrentUICulture) ?? name;
}
