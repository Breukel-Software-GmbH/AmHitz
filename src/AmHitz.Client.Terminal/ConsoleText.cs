using System.Globalization;
using System.Resources;

namespace AmHitz.Client.Terminal;

internal static class ConsoleText
{
    private static readonly ResourceManager Texts = new("AmHitz.Client.Terminal.Texts", typeof(ConsoleText).Assembly);

    public static string Get(string name) => Texts.GetString(name, CultureInfo.CurrentUICulture) ?? name;

    public static string Get(string name, params object?[] values) => string.Format(CultureInfo.CurrentCulture, Get(name), values);
}
