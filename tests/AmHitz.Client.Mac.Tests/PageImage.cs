using System.Runtime.InteropServices;
using AmHitz.Client.Mac;

namespace AmHitz.Tests;

/// <summary>Draws the last page of a PDF file in grey steps in order to measure it.</summary>
internal static class PageImage
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const int PixelsPerPoint = 2;

    /// <summary>Size of the sheet and the outer edges of everything dark on it, in points from the top left.</summary>
    public static (double Width, double Height, CGRect Dark) Measure(byte[] pdf)
    {
        var data = CoreFoundation.CreateData(pdf);
        var provider = CGDataProviderCreateWithCFData(data);
        var document = CGPDFDocumentCreateWithProvider(provider);
        var page = CGPDFDocumentGetPage(document, CGPDFDocumentGetNumberOfPages(document));
        var sheet = CGPDFPageGetBoxRect(page, 0);
        var (width, height) = ((int)Math.Ceiling(sheet.Width * PixelsPerPoint), (int)Math.Ceiling(sheet.Height * PixelsPerPoint));

        var image = new byte[width * height];
        Array.Fill(image, byte.MaxValue);
        var handle = GCHandle.Alloc(image, GCHandleType.Pinned);
        var grey = CGColorSpaceCreateDeviceGray();
        var context = CGBitmapContextCreate(handle.AddrOfPinnedObject(), (nuint)width, (nuint)height, 8, (nuint)width, grey, 0);
        Assert.NotEqual(0, context);
        CGContextScaleCTM(context, PixelsPerPoint, PixelsPerPoint);
        CGContextDrawPDFPage(context, page);
        CGContextRelease(context);
        CGColorSpaceRelease(grey);
        handle.Free();
        CGPDFDocumentRelease(document);
        CGDataProviderRelease(provider);
        CoreFoundation.CFRelease(data);

        int left = width, top = height, right = 0, bottom = 0;
        for (var i = 0; i < image.Length; i++)
        {
            if (image[i] > 127)
                continue;

            var (y, x) = Math.DivRem(i, width);
            (left, top) = (Math.Min(left, x), Math.Min(top, y));
            (right, bottom) = (Math.Max(right, x + 1), Math.Max(bottom, y + 1));
        }

        return (sheet.Width, sheet.Height, new CGRect(
            (double)left / PixelsPerPoint, (double)top / PixelsPerPoint,
            (double)(right - left) / PixelsPerPoint, (double)(bottom - top) / PixelsPerPoint));
    }

    [DllImport(CoreGraphics)]
    private static extern nint CGDataProviderCreateWithCFData(nint data);

    [DllImport(CoreGraphics)]
    private static extern void CGDataProviderRelease(nint provider);

    [DllImport(CoreGraphics)]
    private static extern nint CGPDFDocumentCreateWithProvider(nint provider);

    [DllImport(CoreGraphics)]
    private static extern void CGPDFDocumentRelease(nint document);

    [DllImport(CoreGraphics)]
    private static extern nuint CGPDFDocumentGetNumberOfPages(nint document);

    [DllImport(CoreGraphics)]
    private static extern nint CGPDFDocumentGetPage(nint document, nuint number);

    [DllImport(CoreGraphics)]
    private static extern CGRect CGPDFPageGetBoxRect(nint page, int box);

    [DllImport(CoreGraphics)]
    private static extern nint CGColorSpaceCreateDeviceGray();

    [DllImport(CoreGraphics)]
    private static extern void CGColorSpaceRelease(nint space);

    [DllImport(CoreGraphics)]
    private static extern nint CGBitmapContextCreate(nint data, nuint width, nuint height, nuint bits, nuint row, nint space, uint info);

    [DllImport(CoreGraphics)]
    private static extern void CGContextScaleCTM(nint context, double x, double y);

    [DllImport(CoreGraphics)]
    private static extern void CGContextDrawPDFPage(nint context, nint page);

    [DllImport(CoreGraphics)]
    private static extern void CGContextRelease(nint context);
}
