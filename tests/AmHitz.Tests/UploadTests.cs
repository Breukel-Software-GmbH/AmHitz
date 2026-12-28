using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using AmHitz.Server;

namespace AmHitz.Tests;

/// <summary>Uploaded files: acceptance, refusal and handling of names.</summary>
public sealed class UploadTests : IClassFixture<UploadTests.SmallLimits>
{
    private const string Printer = "Büro";
    private readonly TestWorld _world;

    public UploadTests(SmallLimits app)
    {
        _world = new TestWorld(app);
        app.Time.Advance(TimeSpan.FromMinutes(3));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class SmallLimits : TestApp
    {
        protected override void Configure(AmHitzServerOptions options)
        {
            options.MaxUploadMegabytes = 1;
            options.MaxUploadPages = 5;
        }
    }

    [Theory]
    [InlineData("Invitation.pdf", "Invitation.pdf")]
    [InlineData(@"..\..\Windows\System32\evil.pdf", "evil.pdf")]
    [InlineData("../../etc/evil.PDF", "evil.PDF")]
    [InlineData("Übersicht für Köln.pdf", "Übersicht für Köln.pdf")]
    public async Task Upload_PrintsTheFileAndUsesTheNameOnlyForDisplay(string fileName, string shown)
    {
        var (user, client) = await ClientAsync();
        var pdf = TestPdf.WithPages(5); // exactly the limit

        var job = await TestWorld.ReadAsync<PrintJobInfo>(await UploadAsync(user, client.Id, pdf, fileName));

        Assert.Equal(shown, job.Title);
        var row = await _world.RowAsync(job.Id);
        Assert.Equal(PrintJobSource.Upload, row.Source);
        Assert.Matches("^[0-9a-f]{32}\\.pdf$", row.FileName);
        await client.WorkAsync();
        Assert.Equal(pdf, Assert.Single(client.Prints));
        Assert.Empty(_world.Files());
    }

    [Fact]
    public async Task Upload_RefusesInvalidFilesAndLeavesNothingBehind()
    {
        var (user, client) = await ClientAsync();
        var good = TestPdf.WithPages(1);
        foreach (var (content, name, type, code) in new (byte[], string, string, ErrorCode)[]
                 {
                     (good, "a.exe", "application/pdf", ErrorCode.NotPdf),
                     (good, "a.pdf", "text/html", ErrorCode.NotPdf),
                     ("<html>"u8.ToArray(), "a.pdf", "application/pdf", ErrorCode.NotPdf),
                     ([], "a.pdf", "application/pdf", ErrorCode.NotPdf),
                     ("%PDF-1.7\n"u8.ToArray(), "a.pdf", "application/pdf", ErrorCode.PdfUnreadable),
                     (good[..(good.Length / 2)], "a.pdf", "application/pdf", ErrorCode.PdfUnreadable),
                     (TestPdf.WithPages(0), "a.pdf", "application/pdf", ErrorCode.PdfEmpty),
                     (TestPdf.WithPages(6), "a.pdf", "application/pdf", ErrorCode.PdfTooManyPages),
                     (TestPdf.Encrypted("secret"), "a.pdf", "application/pdf", ErrorCode.PdfEncrypted),
                     (TestPdf.Encrypted(""), "a.pdf", "application/pdf", ErrorCode.PdfEncrypted),
                     (TestPdf.WithPaddedStructure(70), "a.pdf", "application/pdf", ErrorCode.PdfTooCompressed),
                     ([.. good, .. new byte[1024 * 1024]], "a.pdf", "application/pdf", ErrorCode.FileTooLarge),
                 })
        {
            var response = await UploadAsync(user, client.Id, content, name, type);
            await TestWorld.AssertRefusedAsync(
                code == ErrorCode.FileTooLarge ? HttpStatusCode.RequestEntityTooLarge : HttpStatusCode.BadRequest, code, response);
            Assert.Equal(AmHitzText.Describe(code), (await response.Content.ReadFromJsonAsync<ErrorResponse>(PrintContract.Json, Ct))!.Message);
        }

        Assert.Empty(await client.PollAsync());
        Assert.Empty(_world.Files());
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("2.0")]
    public async Task Upload_AcceptsCompressedStructureAndNewerVersions(string version)
    {
        var (user, client) = await ClientAsync();
        var pdf = TestPdf.WithPaddedStructure(1);
        Encoding.ASCII.GetBytes(version).CopyTo(pdf, 5);

        await TestWorld.ReadAsync<PrintJobInfo>(await UploadAsync(user, client.Id, pdf, "a.pdf"));
        await client.WorkAsync();
        Assert.Equal(pdf, Assert.Single(client.Prints));
    }

    [Fact]
    public async Task Upload_WithoutFileOrHeader_IsRefused()
    {
        var (user, client) = await ClientAsync();
        using var web = _world.Web(user);
        var url = Url(client.Id);

        using var noFile = new MultipartFormDataContent { { new StringContent("value"), "field" } };
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.NoFile, await web.PostAsync(url, noFile, Ct));
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.NoFile, await web.PostAsync(url, JsonContent.Create(new { }), Ct));

        web.DefaultRequestHeaders.Remove(PrintContract.RequestHeader);
        using var form = Form(TestPdf.WithPages(1), "a.pdf", "application/pdf");
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.RequestHeaderMissing, await web.PostAsync(url, form, Ct));
        Assert.Empty(await client.PollAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("?deviceId=x&printer=Office&idempotencyKey=00000000-0000-0000-0000-000000000001")]
    [InlineData("?deviceId=00000000-0000-0000-0000-000000000001&printer=Office")]
    [InlineData("?deviceId=00000000-0000-0000-0000-000000000001&idempotencyKey=00000000-0000-0000-0000-000000000001")]
    public async Task Upload_WithoutValidTarget_IsRefusedWithACode(string query)
    {
        using var web = _world.Web(await _world.NewUserAsync());
        using var form = Form(TestPdf.WithPages(1), "a.pdf", "application/pdf");
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.InvalidRequest,
            await web.PostAsync($"{PrintContract.UserPath}/jobs/upload{query}", form, Ct));
    }

    [Fact]
    public async Task Upload_ToAForeignPrinter_IsRefusedWithoutStoringTheFile()
    {
        var (_, client) = await ClientAsync();
        var colleague = await _world.NewUserAsync();

        await TestWorld.AssertRefusedAsync(HttpStatusCode.Forbidden, ErrorCode.PrinterUnavailable,
            await UploadAsync(colleague, client.Id, TestPdf.WithPages(1), "a.pdf"));
        Assert.Empty(_world.Files());
    }

    [Fact]
    public async Task Upload_WithoutInspector_IsSwitchedOff()
    {
        using var app = new WithoutInspector();
        var world = new TestWorld(app);
        var user = await world.NewUserAsync();
        var client = await world.PairedClientAsync(user, new PrinterShare(Printer, PrinterSharing.Owner));

        using var web = world.Web(user);
        using var form = Form(TestPdf.WithPages(1), "a.pdf", "application/pdf");
        await TestWorld.AssertRefusedAsync(HttpStatusCode.BadRequest, ErrorCode.UploadsDisabled, await web.PostAsync(Url(client.Id), form, Ct));
    }

    private async Task<(TestUser User, ReferenceClient Client)> ClientAsync()
    {
        var user = await _world.NewUserAsync();
        return (user, await _world.PairedClientAsync(user, new PrinterShare(Printer, PrinterSharing.Owner)));
    }

    private static string Url(Guid deviceId)
        => $"{PrintContract.UserPath}/jobs/upload?deviceId={deviceId}&printer={Uri.EscapeDataString(Printer)}&idempotencyKey={Guid.NewGuid()}";

    private async Task<HttpResponseMessage> UploadAsync(
        TestUser user, Guid deviceId, byte[] content, string fileName, string type = "application/pdf")
    {
        using var web = _world.Web(user);
        using var form = Form(content, fileName, type);
        return await web.PostAsync(Url(deviceId), form, Ct);
    }

    private static MultipartFormDataContent Form(byte[] content, string fileName, string type)
    {
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(type);
        // Like a browser: the name in UTF-8, without the notation filename*.
        file.Headers.TryAddWithoutValidation("Content-Disposition", $"form-data; name=\"file\"; filename=\"{fileName}\"");
        var form = new MultipartFormDataContent { file };
        form.HeaderEncodingSelector = (_, _) => Encoding.UTF8;
        return form;
    }

    private sealed class WithoutInspector : TestApp
    {
        protected override void AddInspection(AmHitzServerBuilder builder)
        {
        }
    }
}
