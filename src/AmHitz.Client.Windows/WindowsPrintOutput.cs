using System.ComponentModel;
using System.Drawing;
using System.Drawing.Printing;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using global::Windows.Data.Pdf;
using global::Windows.Storage.Streams;

namespace AmHitz.Client.Windows;

/// <summary>
/// Prints with what Windows contains: it renders the PDF pages, and printing runs without a dialog through the print
/// spooler. Paper, tray and duplex follow the default settings of the printer for this user.
/// </summary>
/// <param name="outputFile">Redirects the output to a file, for checks without paper.</param>
public sealed class WindowsPrintOutput(string? outputFile = null) : IPrintOutput
{
    private const int Dpi = 300;

    /// <summary>Windows.Data.Pdf uses 1/96 inch, printing 1/100 inch.</summary>
    private const double ToPrintUnits = 100d / 96d;

    /// <summary>ERROR_CANCELLED; the message comes from Windows in the language of the user.</summary>
    private const int Cancelled = 1223;

    /// <summary>Replaced in tests, because nobody can press "Cancel" there.</summary>
    internal PrintController Controller { get; init; } = new StandardPrintController();

    public IReadOnlyList<string> GetPrinters()
    {
        try
        {
            return [.. PrinterSettings.InstalledPrinters.Cast<string>()];
        }
        catch (Win32Exception)
        {
            return [];
        }
    }

    public void Print(string printer, string title, byte[] pdf)
    {
        using var stream = new InMemoryRandomAccessStream();
        var document = Open(stream, pdf);

        using var print = new PrintDocument
        {
            DocumentName = title,
            PrintController = Controller,
            OriginAtMargins = false,
        };
        print.PrinterSettings.PrinterName = printer;
        if (!print.PrinterSettings.IsValid)
            throw new PrintOutputException(JobFailureReason.PrinterMissing);
        if (outputFile is not null)
        {
            print.PrinterSettings.PrintToFile = true;
            print.PrinterSettings.PrintFileName = outputFile;
        }

        uint number = 0;
        print.QueryPageSettings += (_, e) =>
        {
            using var page = document.GetPage(number);
            e.PageSettings.Landscape = page.Size.Width > page.Size.Height;
        };
        print.PrintPage += (_, e) =>
        {
            using (var page = document.GetPage(number))
                Draw(page, e);
            number++;
            e.HasMorePages = number < document.PageCount;
        };

        try
        {
            print.Print();
        }
        catch (Exception ex) when (number > 0)
        {
            throw PrintOutputException.StoppedAfterPage(number, document.PageCount, ex);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidPrinterException or ExternalException)
        {
            throw new PrintOutputException(JobFailureReason.PrinterRejected, ex.Message, ex);
        }

        // Some printers ask for a file name. If the user cancels, printing ends without an error and without a page.
        if (number == 0)
            throw new PrintOutputException(JobFailureReason.PrinterRejected, new Win32Exception(Cancelled).Message);
    }

    private static PdfDocument Open(InMemoryRandomAccessStream stream, byte[] pdf)
    {
        try
        {
            stream.WriteAsync(pdf.AsBuffer()).AsTask().GetAwaiter().GetResult();
            stream.Seek(0);
            var document = PdfDocument.LoadFromStreamAsync(stream).AsTask().GetAwaiter().GetResult();
            return document.PageCount > 0 ? document : throw new PrintOutputException(JobFailureReason.FileUnreadable);
        }
        catch (Exception ex) when (ex is not PrintOutputException)
        {
            throw new PrintOutputException(JobFailureReason.FileUnreadable, null, ex);
        }
    }

    /// <summary>In original size and centred; only what is larger than the sheet is reduced.</summary>
    private static void Draw(PdfPage page, PrintPageEventArgs e)
    {
        var width = page.Size.Width * ToPrintUnits;
        var height = page.Size.Height * ToPrintUnits;
        var sheet = e.PageBounds;
        var factor = Math.Min(1, Math.Min(sheet.Width / width, sheet.Height / height));
        (width, height) = (width * factor, height * factor);

        using var target = new InMemoryRandomAccessStream();
        page.RenderToStreamAsync(target, new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Max(1, Math.Round(width / 100 * Dpi)),
            DestinationHeight = (uint)Math.Max(1, Math.Round(height / 100 * Dpi)),
        }).AsTask().GetAwaiter().GetResult();
        using var source = target.AsStreamForRead();
        using var image = Image.FromStream(source);

        // The origin is at the printable area, not at the edge of the sheet.
        e.Graphics!.TranslateTransform(-e.PageSettings.HardMarginX, -e.PageSettings.HardMarginY);
        e.Graphics.DrawImage(image, new RectangleF(
            (float)((sheet.Width - width) / 2), (float)((sheet.Height - height) / 2), (float)width, (float)height));
    }
}
