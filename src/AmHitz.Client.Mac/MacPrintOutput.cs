using System.Text;

namespace AmHitz.Client.Mac;

/// <summary>
/// Passes the PDF file without a dialog to CUPS, the print system of macOS, which creates the print data from it. Paper,
/// tray and duplex follow the default settings of the printer for this user.
/// </summary>
public sealed class MacPrintOutput : IPrintOutput
{
    /// <summary>Longest job name the print system accepts, in bytes.</summary>
    private const int MaxTitle = 255;

    public IReadOnlyList<string> GetPrinters() => [.. GetQueues().Select(q => q.Name)];

    public void Print(string printer, string title, byte[] pdf)
    {
        // The print system accepts every file and fails only later on a damaged one.
        using var document = MacPdf.Open(pdf);
        if (document is null || document.PageCount == 0)
            throw new PrintOutputException(JobFailureReason.FileUnreadable);
        if (GetQueues().Find(q => q.Name == printer).Queue is not { } name)
            throw new PrintOutputException(JobFailureReason.PrinterMissing);

        while (Encoding.UTF8.GetByteCount(title) > MaxTitle)
            title = title[..^1];

        using var queue = new CupsQueue(name);
        var (width, height) = queue.GetPaper();
        queue.Print(title, document.FitToSheet(width, height));
    }

    /// <summary>
    /// The name is the one from the system settings. If several printers have it, the unique name of the queue is used
    /// instead; otherwise a sharing would apply to the wrong printer.
    /// </summary>
    private static List<(string Name, string Queue)> GetQueues()
    {
        var all = CupsQueue.GetAll();
        return all
            .Select(a => string.IsNullOrWhiteSpace(a.DisplayName)
                || all.Any(b => b.Name != a.Name && (b.DisplayName == a.DisplayName || b.Name == a.DisplayName))
                    ? (a.Name, a.Name)
                    : (a.DisplayName, a.Name))
            .ToList();
    }
}
