using System.Globalization;
using System.Text;

namespace AmHitz.Sample.Web;

/// <summary>A small PDF. A real application would create it with its report library.</summary>
public static class SampleDocument
{
    public static byte[] Create(string employee, DateTime time)
    {
        var name = new string(employee.Where(char.IsAsciiLetterOrDigit).ToArray());
        var content = "BT /F1 24 Tf 72 740 Td (Delivery note) Tj /F1 12 Tf "
            + $"0 -40 Td (Created by {name} on {time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}) Tj "
            + "0 -30 Td (3 x Notebook, 2 x Pencil, 1 x Stapler) Tj ET 72 640 451 1 re f";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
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
}
