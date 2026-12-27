using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AmHitz.Client;
using AmHitz.Client.Mac;

namespace AmHitz.Tests;

/// <summary>
/// Print system, PDF rendering and keychain of the Mac; skipped on other systems. The keychain is open only in a
/// signed-in session, not over SSH.
/// </summary>
public sealed class MacTests : IDisposable
{
    /// <summary>Queue for printing without paper. The test stops it and starts it again afterwards.</summary>
    private const string QueueVariable = "AMHITZ_TEST_QUEUE";

    private const double A4Width = 21000 * 72d / 2540d;
    private const double A4Height = 29700 * 72d / 2540d;

    private readonly string _item = $"AmHitz Test {Guid.NewGuid():N}";

    public MacTests() => Assert.SkipUnless(OperatingSystem.IsMacOS(), "Only on a Mac.");

    /// <summary>The frame lies 20 pt inside the page; expected is its position on a sheet A4 in portrait format.</summary>
    [Theory]
    [InlineData("0 0 595 842", 0, 20, 20, 555, 802)]
    [InlineData("0 0 842 595", 0, 20, 20, 555, 802)] // Landscape lies turned on the sheet.
    [InlineData("0 0 842 595", 90, 20, 20, 555, 802)] // The file itself turns to portrait.
    [InlineData("0 0 300 400", 0, 167.6, 240.9, 260, 360)] // Smaller keeps its size and stands in the centre.
    [InlineData("-50 70 250 470", 0, 167.6, 240.9, 260, 360)] // The origin is not in the corner.
    [InlineData("0 0 1190 1684", 0, 10, 10, 575, 822)] // Larger than the sheet is reduced.
    public void Page_StandsInOriginalSizeInTheCentreOfTheSheet(string box, int rotation, double left, double top, double width, double height)
    {
        using var document = MacPdf.Open(WithFrame(box, rotation))!;
        var (sheetWidth, sheetHeight, frame) = PageImage.Measure(document.FitToSheet(A4Width, A4Height));

        Assert.Equal(A4Width, sheetWidth, 0.1);
        Assert.Equal(A4Height, sheetHeight, 0.1);
        Assert.Equal(left, frame.X, 1.5);
        Assert.Equal(top, frame.Y, 1.5);
        Assert.Equal(width, frame.Width, 1.5);
        Assert.Equal(height, frame.Height, 1.5);
    }

    [Fact]
    public void AllPages_GetOntoTheSheetInTheSameWay()
    {
        using var document = MacPdf.Open(WithFrame("0 0 300 400", pages: 3))!;
        var sheets = document.FitToSheet(A4Width, A4Height);
        using var result = MacPdf.Open(sheets)!;
        Assert.Equal((3, 3), (document.PageCount, result.PageCount));
        Assert.Equal(167.6, PageImage.Measure(sheets).Dark.X, 1.5);
    }

    /// <summary>Form field and stamp are a black area in the lower left corner, outside of the frame.</summary>
    [Theory]
    [InlineData("/Widget /FT /Tx /T (Name) /V (x)", 4, true)]
    [InlineData("/Stamp", 4, true)]
    [InlineData("/Stamp", 0, false)] // Without print flag only for the screen.
    public void Annotation_IsPrintedAccordingToItsFlag(string type, int flags, bool printed)
    {
        using var document = MacPdf.Open(WithFrame("0 0 595 842", annotation: $"/Subtype {type} /F {flags}"))!;
        var dark = PageImage.Measure(document.FitToSheet(A4Width, A4Height)).Dark;
        Assert.Equal(printed ? 0 : 20, dark.X, 1.5);
        Assert.Equal(printed ? 842 : 822, dark.Y + dark.Height, 1.5);
    }

    [Fact]
    public void TokenProtection_IsReversibleAndDetectsChanges()
    {
        NeedsKeychain();
        var protector = new KeychainTokenProtector(_item);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var value = protector.Protect(token);

        // After a restart the program finds the same key.
        Assert.Equal(token, new KeychainTokenProtector(_item).Unprotect(value));
        Assert.NotEqual(value, protector.Protect(token));
        var data = Convert.FromBase64String(value);
        data[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(Convert.ToBase64String(data)));
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect("AQID"));
    }

    [Fact]
    public void TokenProtection_WithoutKey_CannotBeOpened()
    {
        NeedsKeychain();
        var protector = new KeychainTokenProtector(_item);
        var value = protector.Protect("token");
        Keychain.Delete(_item);

        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(value));
        Assert.Null(Keychain.Read(_item));
    }

    [Fact]
    public void UnusableFileOrMissingPrinter_IsNamed()
    {
        var output = new MacPrintOutput();
        var unknown = $"amhitz-unknown-{Guid.NewGuid():N}";
        Assert.Equal(JobFailureReason.FileUnreadable,
            Assert.Throws<PrintOutputException>(() => output.Print(unknown, "x", "no PDF"u8.ToArray())).Reason);
        Assert.Equal(JobFailureReason.FileUnreadable,
            Assert.Throws<PrintOutputException>(() => output.Print(unknown, "x", TestPdf.Encrypted("secret"))).Reason);
        Assert.Equal(JobFailureReason.PrinterMissing,
            Assert.Throws<PrintOutputException>(() => output.Print(unknown, "x", WithFrame("0 0 595 842"))).Reason);

        // If somebody removes the printer only afterwards, the print system names the reason.
        var error = Assert.Throws<PrintOutputException>(() => new CupsQueue(unknown));
        Assert.Equal(JobFailureReason.PrinterRejected, error.Reason);
        Assert.False(string.IsNullOrEmpty(error.Detail));
    }

    [Fact]
    public async Task Print_ArrivesCompletelyInTheQueue()
    {
        var (queue, name) = GetTestQueue();
        var output = new MacPrintOutput();

        var pdf = WithFrame("0 0 595 842", pages: 400);
        int expected;
        using (var connection = new CupsQueue(queue))
        using (var document = MacPdf.Open(pdf)!)
        {
            var (width, height) = connection.GetPaper();
            var setting = Regex.Match(
                Call("/usr/bin/ipptool", "-tv", $"ipp://localhost/printers/{queue}", "get-printer-attributes.test"),
                @"media-col-default .*?x-dimension=(\d+) y-dimension=(\d+)");
            Assert.Equal(int.Parse(setting.Groups[1].Value) * 72d / 2540d, width, 0.01);
            Assert.Equal(int.Parse(setting.Groups[2].Value) * 72d / 2540d, height, 0.01);
            expected = document.FitToSheet(width, height).Length;
        }

        await WithStoppedQueueAsync(queue, async () =>
        {
            output.Print(name, new string('ü', 300), pdf);

            // Id, user and size: the whole document has arrived, not only its first block.
            Assert.True(expected > 100_000);
            var job = Assert.Single(GetJobs(queue));
            Assert.InRange(int.Parse(job.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2]), expected - 1024, expected + 2048);
        });
    }

    [Fact]
    public async Task Document_TravelsFromTheServerIntoTheQueue()
    {
        var (queue, name) = GetTestQueue();
        NeedsKeychain();
        using var app = new TestApp();
        using var computer = new TestComputer(app);
        computer.Start(new KeychainTokenProtector(_item), new MacPrintOutput());
        await computer.PairAsync();
        computer.Client.SetSharing(name, PrinterSharing.Owner);
        await computer.StepAsync();

        await WithStoppedQueueAsync(queue, async () =>
        {
            var job = await computer.PrintAsync(name);
            await computer.StepAsync();

            Assert.Equal(JobStatus.HandedOver, (await computer.OnServerAsync(job)).Status);
            Assert.Single(GetJobs(queue));
        });
    }

    /// <returns>Name of the queue and the name under which users see it.</returns>
    private static (string Queue, string Name) GetTestQueue()
    {
        var queue = Environment.GetEnvironmentVariable(QueueVariable) ?? "";
        Assert.SkipWhen(queue.Length == 0, $"{QueueVariable} names no queue.");
        var name = Assert.Single(CupsQueue.GetAll(), q => q.Name == queue).DisplayName;
        Assert.Contains(name, new MacPrintOutput().GetPrinters());
        return (queue, name!);
    }

    private static async Task WithStoppedQueueAsync(string queue, Func<Task> check)
    {
        Assert.Empty(GetJobs(queue));
        Call("/usr/sbin/cupsdisable", queue);
        try
        {
            await check();
        }
        finally
        {
            // If a job remains, the queue stays stopped as well: the test must never use paper.
            foreach (var job in GetJobs(queue))
                Call("/usr/bin/cancel", job.Split(' ')[0]);
            Assert.Empty(GetJobs(queue));
            Call("/usr/sbin/cupsenable", queue);
        }
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        try
        {
            Keychain.Delete(_item);
        }
        catch (CryptographicException)
        {
            // Locked: then the test has not created anything either.
        }
    }

    private void NeedsKeychain()
    {
        try
        {
            Keychain.Write(_item, new byte[1]);
        }
        catch (CryptographicException ex)
        {
            Assert.Skip($"Without open keychain: {ex.Message}");
        }
    }

    /// <summary>Waiting jobs, in each line id, user, size in bytes and time.</summary>
    private static List<string> GetJobs(string queue)
        => [.. Call("/usr/bin/lpstat", "-o", queue).Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    private static string Call(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    /// <summary>Equal pages with a frame whose outer edge is 20 pt away from the edge of the page.</summary>
    /// <param name="box">Left, lower, right and upper edge of the page.</param>
    /// <param name="annotation">Entries of an annotation that fills 10 pt in the lower left corner with black.</param>
    private static byte[] WithFrame(string box, int rotation = 0, int pages = 1, string? annotation = null)
    {
        var b = box.Split(' ').Select(z => int.Parse(z, CultureInfo.InvariantCulture)).ToArray();
        var content = $"4 w {b[0] + 22} {b[1] + 22} {b[2] - b[0] - 44} {b[3] - b[1] - 44} re S";
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(4, pages).Select(n => $"{n} 0 R"))}] /Count {pages} >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
        };
        var annotations = annotation is null ? "" : $" /Annots [{pages + 4} 0 R]";
        objects.AddRange(Enumerable.Repeat(
            $"<< /Type /Page /Parent 2 0 R /MediaBox [{box}] /Rotate {rotation} /Contents 3 0 R{annotations} >>", pages));
        if (annotation is not null)
        {
            objects.Add($"<< /Type /Annot {annotation} /Rect [0 0 10 10] /AP << /N {pages + 5} 0 R >> >>");
            objects.Add("<< /Type /XObject /Subtype /Form /BBox [0 0 10 10] /Length 14 >>\nstream\n0 0 10 10 re f\nendstream");
        }

        return TestPdf.Assemble(objects);
    }
}
