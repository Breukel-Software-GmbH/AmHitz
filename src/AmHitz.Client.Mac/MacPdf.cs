using System.Runtime.InteropServices;
using static AmHitz.Client.Mac.ObjectiveC;

namespace AmHitz.Client.Mac;

/// <summary>
/// PDF document in PDFKit, the rendering of macOS. The print system itself and CoreGraphics leave out form fields and
/// stamps; uploaded files may contain both.
/// </summary>
internal sealed partial class MacPdf : IDisposable
{
    private const string PdfKit = "/System/Library/Frameworks/PDFKit.framework/PDFKit";
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    /// <summary>Visible part of a page; the whole page unless the file says otherwise.</summary>
    private const int CropBox = 1;

    private readonly nint _document;

    static MacPdf() => NativeLibrary.Load(PdfKit);

    private MacPdf(nint document) => _document = document;

    public int PageCount => (int)Send(_document, Selector("pageCount"));

    /// <returns><c>null</c> if the file is no readable PDF.</returns>
    public static MacPdf? Open(byte[] pdf)
    {
        using var pool = new AutoreleasePool();
        var data = CoreFoundation.CreateData(pdf);
        var document = Send(Send(Class("PDFDocument"), Selector("alloc")), Selector("initWithData:"), data);
        CoreFoundation.CFRelease(data);
        if (document == 0)
            return null;
        if (Ask(document, Selector("isLocked")) == 0)
            return new MacPdf(document);

        Send(document, Selector("release"));
        return null;
    }

    /// <summary>
    /// Puts each page in original size on the centre of a sheet; only what is larger than the sheet is reduced. Landscape
    /// pages lie turned on the sheet. Without this step the printer would get pages of a foreign size and would decide
    /// itself whether to crop or stretch them or to ask for other paper.
    /// </summary>
    /// <param name="width">Width of the sheet in points.</param>
    /// <param name="height">Height of the sheet in points.</param>
    public byte[] FitToSheet(double width, double height)
    {
        var output = CoreFoundation.CFDataCreateMutable(0, 0);
        var consumer = CGDataConsumerCreateWithCFData(output);
        var context = CGPDFContextCreate(consumer, new CGRect(0, 0, width, height), 0);
        try
        {
            for (var number = 0; number < PageCount; number++)
            {
                using var pool = new AutoreleasePool();
                var page = Send(_document, Selector("pageAtIndex:"), number);
                HideWhatIsNotPrinted(page);

                CGPDFContextBeginPage(context, 0);
                CGContextConcatCTM(context, GetPosition(Send(page, Selector("pageRef")), width, height));
                Send(page, Selector("drawWithBox:toContext:"), CropBox, context);
                CGPDFContextEndPage(context);
            }

            CGPDFContextClose(context);
            return CoreFoundation.GetBytes(output);
        }
        finally
        {
            CGContextRelease(context);
            CGDataConsumerRelease(consumer);
            CoreFoundation.CFRelease(output);
        }
    }

    public void Dispose() => Send(_document, Selector("release"));

    /// <summary>Notes and links have no print flag and belong only on the screen.</summary>
    private static void HideWhatIsNotPrinted(nint page)
    {
        var annotations = Send(page, Selector("annotations"));
        var count = Send(annotations, Selector("count"));
        for (nint i = 0; i < count; i++)
        {
            var annotation = Send(annotations, Selector("objectAtIndex:"), i);
            if (Ask(annotation, Selector("shouldPrint")) == 0)
                Set(annotation, Selector("setShouldDisplay:"), 0);
        }
    }

    /// <summary>PDFKit draws the page upright and with its lower left corner at the origin.</summary>
    private static AffineTransform GetPosition(nint page, double sheetWidth, double sheetHeight)
    {
        var box = CGPDFPageGetBoxRect(page, CropBox);
        var (width, height) = CGPDFPageGetRotationAngle(page) % 180 == 0 ? (box.Width, box.Height) : (box.Height, box.Width);
        if (width > height == sheetWidth > sheetHeight)
        {
            var f = Math.Min(1, Math.Min(sheetWidth / width, sheetHeight / height));
            return new AffineTransform(f, 0, 0, f, (sheetWidth - f * width) / 2, (sheetHeight - f * height) / 2);
        }

        // Turned by 90 degrees counterclockwise.
        var g = Math.Min(1, Math.Min(sheetWidth / height, sheetHeight / width));
        return new AffineTransform(0, g, -g, 0, (sheetWidth + g * height) / 2, (sheetHeight - g * width) / 2);
    }

    /// <summary>Structure of <c>CGAffineTransform</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct AffineTransform(double A, double B, double C, double D, double X, double Y);

    [LibraryImport(CoreGraphics)]
    private static partial CGRect CGPDFPageGetBoxRect(nint page, int box);

    [LibraryImport(CoreGraphics)]
    private static partial int CGPDFPageGetRotationAngle(nint page);

    [LibraryImport(CoreGraphics)]
    private static partial nint CGDataConsumerCreateWithCFData(nint data);

    [LibraryImport(CoreGraphics)]
    private static partial void CGDataConsumerRelease(nint consumer);

    [LibraryImport(CoreGraphics)]
    private static partial nint CGPDFContextCreate(nint consumer, in CGRect mediaBox, nint auxiliaryInfo);

    [LibraryImport(CoreGraphics)]
    private static partial void CGPDFContextBeginPage(nint context, nint pageInfo);

    [LibraryImport(CoreGraphics)]
    private static partial void CGPDFContextEndPage(nint context);

    [LibraryImport(CoreGraphics)]
    private static partial void CGPDFContextClose(nint context);

    [LibraryImport(CoreGraphics)]
    private static partial void CGContextConcatCTM(nint context, AffineTransform transform);

    [LibraryImport(CoreGraphics)]
    private static partial void CGContextRelease(nint context);
}
