using System.Drawing;
using System.Drawing.Printing;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using AmHitz.Client;
using AmHitz.Client.Windows;
using global::Windows.Data.Pdf;
using global::Windows.Storage.Streams;

namespace AmHitz.Tests;

/// <summary>Output through the real print spooler of Windows to a file, without paper.</summary>
public sealed class WindowsTests(TestApp app) : IClassFixture<TestApp>, IDisposable
{
    private const string PdfPrinter = "Microsoft Print to PDF";
    private const int A4Width = 595;
    private const int A4Height = 842;
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"amhitz-print-{Guid.NewGuid():N}.pdf");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Print_KeepsPageCountOrientationAndDimensions()
    {
        CreateOutput().Print(PdfPrinter, "Test print", TestPdf.WithFrames((A4Width, A4Height), (A4Height, A4Width), (300, 400)));

        var pdf = await OpenAsync(await ReadOutputAsync());
        Assert.Equal(3u, pdf.PageCount);

        // The frame lies 20 pt inside the page. Smaller pages are not enlarged and stand in the centre.
        await CheckFrameAsync(pdf, 0, portrait: true, new RectangleF(20, 20, A4Width - 40, A4Height - 40));
        await CheckFrameAsync(pdf, 1, portrait: false, new RectangleF(20, 20, A4Height - 40, A4Width - 40));
        await CheckFrameAsync(pdf, 2, portrait: true, new RectangleF((A4Width - 300) / 2f + 20, (A4Height - 400) / 2f + 20, 260, 360));
    }

    [Fact]
    public async Task PageThatIsTooLarge_IsReducedToTheSheet()
    {
        CreateOutput().Print(PdfPrinter, "Test print", TestPdf.WithFrames((2 * A4Width, 2 * A4Height)));

        var pdf = await OpenAsync(await ReadOutputAsync());
        await CheckFrameAsync(pdf, 0, portrait: true, new RectangleF(10, 10, A4Width - 20, A4Height - 20));
    }

    [Fact]
    public async Task Document_TravelsFromTheServerThroughTheSpooler()
    {
        using var computer = new TestComputer(app);
        computer.Start(new DpapiTokenProtector(), CreateOutput());
        await computer.PairAsync();
        computer.Client.SetSharing(PdfPrinter, PrinterSharing.Owner);
        await computer.StepAsync();

        var job = await computer.PrintAsync(PdfPrinter);
        await computer.StepAsync();

        Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
        Assert.Equal((await OpenAsync(TestApp.Document)).PageCount, (await OpenAsync(await ReadOutputAsync())).PageCount);
    }

    [Fact]
    public void UnusableFileOrMissingPrinter_IsNamed()
    {
        var output = new WindowsPrintOutput(_file);
        Assert.Equal(JobFailureReason.FileUnreadable,
            Assert.Throws<PrintOutputException>(() => output.Print(PdfPrinter, "x", "no PDF"u8.ToArray())).Reason);
        Assert.Equal(JobFailureReason.PrinterMissing,
            Assert.Throws<PrintOutputException>(() => output.Print($"Unknown {Guid.NewGuid():N}", "x", TestPdf.WithPages(1))).Reason);
        Assert.Equal(JobFailureReason.FileUnreadable,
            Assert.Throws<PrintOutputException>(() => output.Print(PdfPrinter, "x", TestPdf.Encrypted("secret"))).Reason);
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public void RefusalOfThePrintSystem_IsNamedAsSuch()
    {
        CreateOutput();
        var output = new WindowsPrintOutput(Path.Combine(_file, "missing folder", "x.pdf"));
        var error = Assert.Throws<PrintOutputException>(() => output.Print(PdfPrinter, "x", TestPdf.WithPages(1)));

        // Nothing has reached the printer, so the job may be repeated.
        Assert.Equal(JobFailureReason.PrinterRejected, error.Reason);
        Assert.False(string.IsNullOrEmpty(error.Detail));
    }

    [Fact]
    public void CancelledFileDialog_IsNotReportedAsHandedOver()
    {
        CreateOutput();
        var output = new WindowsPrintOutput { Controller = new CancellingController() };
        var error = Assert.Throws<PrintOutputException>(() => output.Print(PdfPrinter, "x", TestPdf.WithPages(1)));

        Assert.Equal(JobFailureReason.PrinterRejected, error.Reason);
        Assert.False(string.IsNullOrEmpty(error.Detail));
    }

    [Fact]
    public void TokenProtection_IsReversibleAndDetectsChanges()
    {
        var protector = new DpapiTokenProtector();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var value = protector.Protect(token);

        Assert.Equal(token, protector.Unprotect(value));
        var data = Convert.FromBase64String(value);
        Assert.Equal(-1, data.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(token).AsSpan(0, 16)));
        data[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(Convert.ToBase64String(data)));
    }

    public void Dispose() => File.Delete(_file);

    private WindowsPrintOutput CreateOutput()
    {
        var output = new WindowsPrintOutput(_file);
        Assert.SkipUnless(output.GetPrinters().Contains(PdfPrinter), $"\"{PdfPrinter}\" is not set up.");
        return output;
    }

    /// <summary>Behaves like Windows when the user cancels the dialog for the file name.</summary>
    private sealed class CancellingController : PrintController
    {
        public override void OnStartPrint(PrintDocument document, PrintEventArgs e) => e.Cancel = true;
    }

    /// <summary>The spooler completes the file only after the handover.</summary>
    private async Task<byte[]> ReadOutputAsync()
    {
        for (var i = 0; ; i++)
        {
            try
            {
                var content = await File.ReadAllBytesAsync(_file, Ct);
                if (content.AsSpan().LastIndexOf("%%EOF"u8) > 0)
                    return content;
            }
            catch (IOException) when (i < 100)
            {
            }

            Assert.True(i < 100, "The output was not completed.");
            await Task.Delay(100, Ct);
        }
    }

    private static async Task<PdfDocument> OpenAsync(byte[] content)
    {
        var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(content.AsBuffer());
        stream.Seek(0);
        return await PdfDocument.LoadFromStreamAsync(stream);
    }

    /// <summary>Finds the outermost dark points and compares them with the expected frame (in points, within 2 pt).</summary>
    private static async Task CheckFrameAsync(PdfDocument pdf, uint number, bool portrait, RectangleF expected)
    {
        using var page = pdf.GetPage(number);
        Assert.Equal(portrait, page.Size.Height > page.Size.Width);

        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream);
        using var source = stream.AsStreamForRead();
        using var image = new Bitmap(source);
        int left = image.Width, top = image.Height, right = 0, bottom = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                if (image.GetPixel(x, y).GetBrightness() > 0.5f)
                    continue;
                (left, top) = (Math.Min(left, x), Math.Min(top, y));
                (right, bottom) = (Math.Max(right, x), Math.Max(bottom, y));
            }
        }

        const float toPoints = 72f / 96f;
        Assert.Equal(expected.Left, left * toPoints, 2f);
        Assert.Equal(expected.Top, top * toPoints, 2f);
        Assert.Equal(expected.Right, right * toPoints, 2f);
        Assert.Equal(expected.Bottom, bottom * toPoints, 2f);
    }
}
