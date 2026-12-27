using System.Globalization;
using System.Text;

namespace AmHitz.Server.Internal;

/// <summary>
/// One A4 page to check printer and dimensions: frame, scales, font sizes, grey steps and fine lines. The PDF uses only
/// standard fonts, so no library is needed.
/// </summary>
internal static class TestPage
{
    private const double Millimetre = 72 / 25.4;
    private const double Width = 210;
    private const double Height = 297;
    private const double RightEdge = 185;
    private static readonly double[] LineWidths = [0.1, 0.25, 0.5, 1, 1.5, 2];

    /// <summary>Widths of Helvetica from space to tilde in thousandths of the font size.</summary>
    private static readonly int[] Widths =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278,
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556,
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778,
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556,
        333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556,
        556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,
    ];

    private static readonly Encoding WinAnsi = CodePagesEncodingProvider.Instance.GetEncoding(
        1252, new EncoderReplacementFallback("?"), DecoderFallback.ReplacementFallback)!;

    public static byte[] Create(string printer, string device, DateTimeOffset now)
    {
        var page = new StringBuilder();
        Rectangle(20, 20, 170, 257, 1);

        Write(30, 34, ServerText.Get("TestPage"), 20, bold: true);
        Write(30, 44, ServerText.Get("TestPage_Intro"));
        Write(30, 52, ServerText.Get("TestPage_Printer", printer));
        Write(30, 58, ServerText.Get("TestPage_Device", device));
        Write(30, 64, ServerText.Get("TestPage_Time", now.ToString("g", CultureInfo.CurrentCulture)));

        Write(30, 76, ServerText.Get("TestPage_Measure"), 13, bold: true);
        Write(30, 83, ServerText.Get("TestPage_Frame"));
        Write(30, 89, ServerText.Get("TestPage_Scales"));
        Line(30, 105, 130, 105, 0.8);
        Line(165, 105, 165, 205, 0.8);
        for (var mm = 0; mm <= 100; mm += 5)
        {
            var length = mm % 10 == 0 ? 5 : 3;
            Line(30 + mm, 105, 30 + mm, 105 - length, 0.4);
            Line(165, 105 + mm, 165 + length, 105 + mm, 0.4);
            if (mm % 20 != 0)
                continue;
            Write(29 + mm, 109, $"{mm}", 8);
            Write(157, 106 + mm, $"{mm}", 8);
        }

        Write(30, 126, ServerText.Get("TestPage_Font"), 13, bold: true);
        var top = 133d;
        foreach (var size in new[] { 6, 8, 10, 12, 14 })
        {
            Write(30, top, ServerText.Get("TestPage_Sample", size), size, right: 155);
            top += 3 + 0.45 * size;
        }

        Write(30, 180, ServerText.Get("TestPage_Grey"), 13, bold: true);
        for (var step = 0; step <= 10; step++)
        {
            page.Append(Invariant($"{1 - step / 10d:0.##} g {30 + 10 * step} {Height - 198} 10 12 re f\n"));
            Write(33 + 10 * step, 202, $"{10 * step}", 8);
        }

        Rectangle(30, 186, 110, 12, 0.4);
        Write(30, 218, ServerText.Get("TestPage_Lines"), 13, bold: true);
        for (var i = 0; i < LineWidths.Length; i++)
        {
            Line(30, 228 + 6 * i, 110, 228 + 6 * i, LineWidths[i]);
            Write(114, 229 + 6 * i, $"{LineWidths[i]} pt", 8);
        }

        return Assemble(page.ToString());

        // Coordinates are millimetres from the top left; widths and font sizes are points.
        void Line(double x1, double y1, double x2, double y2, double width)
            => page.Append(Invariant($"{width / Millimetre:0.####} w {x1:0.##} {Height - y1:0.##} m {x2:0.##} {Height - y2:0.##} l S\n"));

        void Rectangle(double x, double y, double w, double h, double width)
            => page.Append(Invariant($"{width / Millimetre:0.####} w {x:0.##} {Height - y - h:0.##} {w:0.##} {h:0.##} re S\n"));

        // One line each: long names must neither move anything nor run over the frame.
        void Write(double x, double baseline, string text, double size = 10, bool bold = false, double right = RightEdge)
            => page.Append(Invariant(
                $"0 g BT /{(bold ? "F2" : "F1")} {size / Millimetre:0.####} Tf {x:0.##} {Height - baseline:0.##} Td <{Convert.ToHexString(Fit(text, size, bold, right - x))}> Tj ET\n"));
    }

    private static byte[] Fit(string text, double size, bool bold, double available)
    {
        var bytes = WinAnsi.GetBytes(AmHitzText.Clean(text));
        // The bold font is up to a tenth wider.
        var left = available * Millimetre / size * 1000 / (bold ? 1.1 : 1);
        var count = 0;
        while (count < bytes.Length && (left -= WidthOf(bytes[count])) >= 0)
            count++;
        return bytes[..count];
    }

    private static int WidthOf(byte character) => character switch
    {
        >= 32 and < 127 => Widths[character - 32],
        0x80 or 0xDF or 0xE4 or 0xF6 or 0xFC => 556, // € ß ä ö ü
        _ => 1000, // No character is wider.
    };

    private static byte[] Assemble(string content)
    {
        // The content uses millimetres as unit.
        content = Invariant($"{Millimetre:0.######} 0 0 {Millimetre:0.######} 0 0 cm\n") + content;
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            Invariant($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Width * Millimetre:0.##} {Height * Millimetre:0.##}] /Contents 4 0 R /Resources << /Font << /F1 5 0 R /F2 6 0 R >> >> >>"),
            $"<< /Length {content.Length} >>\nstream\n{content}endstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>",
        ];

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var table = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
