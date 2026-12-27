using System.Text.Json;
using AmHitz.Client;
using AmHitz.Client.Terminal;

namespace AmHitz.PrintProgram;

/// <summary>
/// Settings for a delivered client: the optional file <c>amhitz.json</c> next to the program.
/// </summary>
public sealed record Configuration(
    string? Server = null, string? AppName = null, string? AppId = null, bool AllowHttp = false, string? DataDirectory = null)
{
    public const string FileName = "amhitz.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <exception cref="FormatException">With a message for the user.</exception>
    public static ClientOptions Load(string directory)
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
        if (NotEmpty(file.Server) is { } address && !ServerAddress.TryParse(address, out server))
            throw new FormatException(ConsoleText.Get("InvalidServer", address));

        return new ClientOptions
        {
            AppId = NotEmpty(file.AppId) ?? "AmHitz.PrintClient",
            AppName = NotEmpty(file.AppName) ?? "AmHitz Print Client",
            Server = server,
            AllowHttp = file.AllowHttp,
            DataDirectory = NotEmpty(file.DataDirectory),
        };
    }

    private static string? NotEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
