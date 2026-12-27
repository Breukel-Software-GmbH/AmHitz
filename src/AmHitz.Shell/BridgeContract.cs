using System.Text.Json;
using System.Text.Json.Serialization;

namespace AmHitz.Shell;

/// <summary>Constants of the bridge contract, see <c>docs/reference/bridge-contract.md</c>.</summary>
public static class BridgeContract
{
    /// <summary>Rises with every change that older pages no longer understand.</summary>
    public const int Version = 1;

    public const int MaxMessageLength = 4096;
    public const int MaxIdLength = 64;

    internal const string Hello = "hello";
}

/// <summary>Error codes for the page. A module may use others of its own.</summary>
public static class BridgeError
{
    public const string Invalid = "invalid";
    public const string VersionUnsupported = "versionUnsupported";
    public const string NotConnected = "notConnected";
    public const string UnknownMethod = "unknownMethod";
    public const string Busy = "busy";
    public const string Declined = "declined";
    public const string Failed = "failed";
}

/// <summary>Reports an error code to the page.</summary>
public sealed class BridgeException(string code, Exception? inner = null) : Exception($"Bridge error '{code}'.", inner)
{
    public string Code { get; } = code;
}

/// <summary>Reads what the page sends.</summary>
public static class BridgeData
{
    internal static JsonSerializerOptions Json { get; } = CreateJson();

    /// <summary>
    /// All constructor parameters without a default value are required. Wrong types are errors, unknown fields are not.
    /// </summary>
    /// <exception cref="BridgeException"><see cref="BridgeError.Invalid"/></exception>
    public static T Read<T>(JsonElement data) where T : class
    {
        try
        {
            if (data.ValueKind == JsonValueKind.Object && data.Deserialize<T>(Json) is { } value)
                return value;
        }
        catch (JsonException ex)
        {
            throw new BridgeException(BridgeError.Invalid, ex);
        }

        throw new BridgeException(BridgeError.Invalid);
    }

    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            AllowDuplicateProperties = false,
            MaxDepth = 8,
            NumberHandling = JsonNumberHandling.Strict,
            PropertyNameCaseInsensitive = false,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
