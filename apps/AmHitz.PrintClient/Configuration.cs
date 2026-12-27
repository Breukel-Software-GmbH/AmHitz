using System.Text.Json;
using AmHitz.Client;

namespace AmHitz.Terminal;

/// <summary>
/// Settings for a delivered client: the optional file <c>amhitz.json</c> next to the program, and environment variables,
/// which take precedence.
/// </summary>
public sealed record Configuration(
    string? Server = null, string? AppName = null, string? AppId = null, bool AllowHttp = false, string? DataDirectory = null)
{
    public const string FileName = "amhitz.json";
    public const string ServerVariable = "AMHITZ_SERVER";
    public const string CodeVariable = "AMHITZ_CODE";
    public const string DataVariable = "AMHITZ_DATA";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <exception cref="FormatException">With a message for the user.</exception>
    public static ClientOptions Load(string directory, Func<string, string?> environment)
    {
        var path = Path.Combine(directory, FileName);
        Configuration file;
        try
        {
            file = File.Exists(path) ? JsonSerializer.Deserialize<Configuration>(File.ReadAllText(path), Json) ?? new() : new();
        }
        catch (JsonException ex)
        {
            throw new FormatException(ConsoleText.Get("InvalidConfiguration", path, ex.Message), ex);
        }

        Uri? server = null;
        var address = NotEmpty(environment(ServerVariable)) ?? NotEmpty(file.Server);
        if (address is not null && !ServerAddress.TryParse(address, out server))
            throw new FormatException(ConsoleText.Get("InvalidServer", address));

        return new ClientOptions
        {
            AppId = NotEmpty(file.AppId) ?? "AmHitz.PrintClient",
            AppName = NotEmpty(file.AppName) ?? "AmHitz Print Client",
            Server = server,
            AllowHttp = file.AllowHttp,
            DataDirectory = NotEmpty(environment(DataVariable)) ?? NotEmpty(file.DataDirectory),
        };
    }

    private static string? NotEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
