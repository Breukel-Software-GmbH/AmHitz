using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace AmHitz.Tests;

/// <summary>Small PDF files for the tests.</summary>
public static class TestPdf
{
    public static byte[] WithPages(int count)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(3, count).Select(n => $"{n} 0 R"))}] /Count {count} >>",
        };
        objects.AddRange(Enumerable.Repeat("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>", count));
        return Assemble(objects);
    }

    /// <summary>One page for each size with a frame whose outer edge is 20 pt away from the edge of the page.</summary>
    public static byte[] WithFrames(params (int Width, int Height)[] pages)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', pages.Select((_, i) => $"{3 + 2 * i} 0 R"))}] /Count {pages.Length} >>",
        };
        foreach (var (width, height) in pages)
        {
            var content = $"4 w 22 22 {width - 44} {height - 44} re S";
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Contents {objects.Count + 2} 0 R >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }

        return Assemble(objects);
    }

    /// <summary>
    /// Valid PDF with one page. Catalog, page tree and page are in a compressed object stream that is padded with spaces.
    /// </summary>
    public static byte[] WithPaddedStructure(int megabytes)
    {
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >> ",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >> ",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >> ",
        ];
        var offsets = $"1 0 2 {objects[0].Length} 3 {objects[0].Length + objects[1].Length} ";
        var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(Encoding.ASCII.GetBytes(offsets + string.Concat(objects)));
            var block = new byte[1024 * 1024];
            block.AsSpan().Fill((byte)' ');
            for (var i = 0; i < megabytes; i++)
                zlib.Write(block);
        }

        var pdf = new MemoryStream();
        Write("%PDF-1.5\n");
        var stream = (int)pdf.Position;
        Write($"4 0 obj\n<< /Type /ObjStm /N 3 /First {offsets.Length} /Filter /FlateDecode /Length {packed.Length} >>\nstream\n");
        pdf.Write(packed.ToArray());
        Write("\nendstream\nendobj\n");

        // Cross-reference stream: 1 byte type, 4 bytes offset or stream, 2 bytes index in the stream.
        var table = (int)pdf.Position;
        (byte Type, int Value, short Index)[] entries =
            [(0, 0, -1), (2, 4, 0), (2, 4, 1), (2, 4, 2), (1, stream, 0), (1, table, 0)];
        Write($"5 0 obj\n<< /Type /XRef /Size 6 /W [1 4 2] /Root 1 0 R /Length {entries.Length * 7} >>\nstream\n");
        var row = new byte[7];
        foreach (var (type, value, index) in entries)
        {
            row[0] = type;
            BinaryPrimitives.WriteInt32BigEndian(row.AsSpan(1), value);
            BinaryPrimitives.WriteInt16BigEndian(row.AsSpan(5), index);
            pdf.Write(row);
        }

        Write($"\nendstream\nendobj\nstartxref\n{table}\n%%EOF\n");
        return pdf.ToArray();

        void Write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));
    }

    /// <summary>One page, protected with the standard security handler (revision 2, 40 bit).</summary>
    /// <param name="userPassword">Empty: opens without a password but is restricted.</param>
    public static byte[] Encrypted(string userPassword)
    {
        const int permissions = -4;
        var padding = Convert.FromHexString("28BF4E5E4E758A4164004E56FFFA01082E2E00B6D0683E802F0CA9FE6453697A");
        var id = new byte[16];
        var owner = Rc4(MD5.HashData(Pad("owner"))[..5], Pad(userPassword));
        var rights = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(rights, permissions);
        var user = Rc4(MD5.HashData([.. Pad(userPassword), .. owner, .. rights, .. id])[..5], padding);
        return Assemble(
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>",
            $"<< /Filter /Standard /V 1 /R 2 /P {permissions} /O <{Convert.ToHexString(owner)}> /U <{Convert.ToHexString(user)}> >>",
        ], $" /Encrypt 4 0 R /ID [<{Convert.ToHexString(id)}> <{Convert.ToHexString(id)}>]");

        byte[] Pad(string password) => [.. Encoding.ASCII.GetBytes(password).Concat(padding).Take(32)];
    }

    public static byte[] Assemble(IReadOnlyList<string> objects, string trailer = "")
    {
        var text = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(text.Length);
            text.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var table = text.Length;
        text.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            text.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        text.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R{trailer} >>\nstartxref\n{table}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(text.ToString());
    }

    private static byte[] Rc4(byte[] key, byte[] data)
    {
        var state = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + state[i] + key[i % key.Length]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
        }

        var result = new byte[data.Length];
        for (int n = 0, i = 0, j = 0; n < data.Length; n++)
        {
            i = (i + 1) & 255;
            j = (j + state[i]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
            result[n] = (byte)(data[n] ^ state[(state[i] + state[j]) & 255]);
        }

        return result;
    }
}
