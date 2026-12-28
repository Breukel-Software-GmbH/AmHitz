using System.Globalization;
using System.Text.Json;
using AmHitz.Client;

namespace AmHitz.Tests;

public sealed class ContractTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void EveryValue_HasAText(string language)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        try
        {
            Check<ErrorCode>(AmHitzText.Describe);
            Check<JobStatus>(AmHitzText.Describe);
            Check<JobFailureReason>(AmHitzText.Describe);
            Check<PrinterSharing>(AmHitzText.Describe);
            Check<ConnectionStatus>(ClientText.Describe);
            Check<LocalJobStatus>(ClientText.Describe);
            Assert.Equal(language == "de", AmHitzText.Describe(JobStatus.HandedOver).Contains("übergeben"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }

        static void Check<T>(Func<T, string> describe) where T : struct, Enum
            => Assert.All(Enum.GetValues<T>(), value =>
            {
                var text = describe(value);
                Assert.False(text.Length == 0 || text.Contains('_'), $"{typeof(T).Name}.{value}");
                // Nobody knows whether paper has come out.
                Assert.DoesNotMatch("^(printed|gedruckt)", text.ToLowerInvariant());
            });
    }

    [Fact]
    public void Json_UsesNamesAndToleratesNewReasonsAndStates()
    {
        var json = JsonSerializer.Serialize(new ReceiptRequest(false, null, JobFailureReason.PrinterMissing), PrintContract.Json);
        Assert.Contains("\"reason\":\"printerMissing\"", json);
        Assert.Equal(JobFailureReason.PrinterMissing, Read("\"printerMissing\"").Reason);
        Assert.Equal(JobFailureReason.Other, Read("\"somethingNew\"").Reason);
        Assert.Null(Read("null").Reason);
        Assert.Throws<JsonException>(() => Read("3"));
        Assert.Equal([JobStatus.HandedOver, JobStatus.Unknown],
            JsonSerializer.Deserialize<JobStatus[]>("""["handedOver","somethingNew"]""", PrintContract.Json)!);

        static ReceiptRequest Read(string reason)
            => JsonSerializer.Deserialize<ReceiptRequest>($"{{\"handedOver\":false,\"reason\":{reason}}}", PrintContract.Json)!;
    }

    [Fact]
    public void Secrets_DoNotAppearInTheTextForm()
    {
        object[] values =
        [
            new PairingRequest("SECRET", Guid.NewGuid(), "x"),
            new PairingResponse(Guid.NewGuid(), "SECRET", default, "", "", 4, 1),
            new DeviceTokenResponse("SECRET", default),
            new DownloadGrant("SECRET", default),
            new PairingCode("SECRET", default),
        ];
        Assert.All(values, v => Assert.DoesNotContain("SECRET", v.ToString()));
    }
}
