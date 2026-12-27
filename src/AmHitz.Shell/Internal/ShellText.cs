using System.Globalization;
using System.Resources;

namespace AmHitz.Shell.Internal;

internal static class ShellText
{
    private static readonly ResourceManager Texts = new("AmHitz.Shell.Texts", typeof(ShellText).Assembly);

    public static string Get(string name) => Texts.GetString(name, CultureInfo.CurrentUICulture) ?? name;

    public static string Get(string name, params object?[] values) => string.Format(CultureInfo.CurrentCulture, Get(name), values);
}
