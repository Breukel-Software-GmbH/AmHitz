using System.Globalization;
using System.Resources;

namespace AmHitz.Server.Internal;

internal static class ServerText
{
    private static readonly ResourceManager Texts = new("AmHitz.Server.Texts", typeof(ServerText).Assembly);

    public static string Get(string name) => Texts.GetString(name, CultureInfo.CurrentUICulture) ?? name;

    public static string Get(string name, params object[] values) => string.Format(CultureInfo.CurrentCulture, Get(name), values);
}
