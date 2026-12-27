using System.Text.Json;
using System.Text.Json.Serialization;

namespace AmHitz;

/// <summary>Constants of the print contract, see <c>docs/reference/print-contract.md</c>.</summary>
public static class PrintContract
{
    /// <summary>Rises with every change that older clients no longer understand.</summary>
    public const int Version = 1;

    public const string DevicePath = "/amhitz/print/device";
    public const string UserPath = "/amhitz/print";

    public const string VersionHeader = "X-AmHitz-Contract";
    public const string DownloadTokenHeader = "X-AmHitz-Download-Token";

    /// <summary>Required on changing calls of the user endpoints. A foreign page cannot set it without CORS approval.</summary>
    public const string RequestHeader = "X-AmHitz-Request";

    /// <summary>Settings of both sides; they do not depend on those of the host application.</summary>
    public static JsonSerializerOptions Json { get; } = CreateJson();

    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new FailureReasonConverter());
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    /// <summary>New reasons do not need a new contract version, so an unknown one must not be an error.</summary>
    private sealed class FailureReasonConverter : JsonConverter<JobFailureReason>
    {
        public override JobFailureReason Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException();

            var text = reader.GetString();
            foreach (var reason in Enum.GetValues<JobFailureReason>())
            {
                if (Name(reason) == text)
                    return reason;
            }

            return JobFailureReason.Other;
        }

        public override void Write(Utf8JsonWriter writer, JobFailureReason value, JsonSerializerOptions options)
            => writer.WriteStringValue(Name(value));

        private static string Name(JobFailureReason reason) => JsonNamingPolicy.CamelCase.ConvertName(reason.ToString());
    }
}
