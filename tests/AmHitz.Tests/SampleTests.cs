using System.Net;
using System.Net.Http.Json;
using AmHitz.Sample.Web;
using AmHitz.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using UglyToad.PdfPig;

namespace AmHitz.Tests;

/// <summary>The sample application, used as its page and a print client do.</summary>
public sealed class SampleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sample_PrintsItsDocument()
    {
        var folder = Directory.CreateTempSubdirectory("amhitz-sample-");
        await using (var factory = new WebApplicationFactory<SampleDb>()
            .WithWebHostBuilder(b => b.UseEnvironment("Development").UseSetting("DataDirectory", folder.FullName)))
        {
            using var web = factory.CreateClient();
            Assert.Contains("AmHitz sample", await web.GetStringAsync("/", Ct));
            Assert.Equal(HttpStatusCode.Unauthorized, (await web.GetAsync($"{PrintContract.UserPath}/targets", Ct)).StatusCode);

            web.DefaultRequestHeaders.Add(PrintContract.RequestHeader, "1");
            (await web.PostAsync("/sample/sign-in/1", null, Ct)).EnsureSuccessStatusCode();
            var code = await TestWorld.ReadAsync<PairingCode>(await web.PostAsync($"{PrintContract.UserPath}/pairing-codes", null, Ct));
            var client = new ReferenceClient(factory.CreateClient());
            Assert.Equal("Alex", (await client.PairAsync(code.Code)).UserName);
            await client.SetPrintersAsync(new PrinterShare("Office", PrinterSharing.Owner));
            await client.PollAsync();

            var response = await web.PostAsJsonAsync($"{PrintContract.UserPath}/sample-document",
                new PrintRequest(client.Id, "Office", Guid.NewGuid(), "Delivery note"), Ct);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
            await client.WorkAsync();

            using var document = PdfDocument.Open(Assert.Single(client.Prints));
            Assert.Contains("Created by Alex", document.GetPage(1).Text);
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        folder.Delete(recursive: true);
    }
}
