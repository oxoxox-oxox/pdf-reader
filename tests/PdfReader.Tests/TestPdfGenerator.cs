using System.Globalization;
using System.Text;

namespace PdfReader.Tests;

/// <summary>
/// Deterministic pure-C# PDF generator for fast integration tests (supports 1000+ pages & hierarchical outlines).
/// </summary>
public static class TestPdfGenerator
{
    public static void GeneratePdf(string outputPath, int pageCount, bool includeOutline = true)
    {
        var objects = new List<byte[]>();
        int AddObj(string content)
        {
            objects.Add(Encoding.ASCII.GetBytes(content));
            return objects.Count; // 1-based PDF object number
        }

        // 1: Catalog (placeholder, updated later)
        var catalogId = AddObj("");
        // 2: Pages (placeholder)
        var pagesId = AddObj("");
        // 3: Font Helvetica
        var fontId = AddObj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

        var pageIds = new int[pageCount];
        for (var i = 0; i < pageCount; i++)
        {
            var pNum = i + 1;
            var streamText = $"""
                BT
                /F1 16 Tf
                72 760 Td
                (Chapter Page {pNum}: High-Performance PDF Rendering) Tj
                0 -28 Td
                /F1 12 Tf
                (The quick brown fox jumps over the lazy dog on page {pNum}.) Tj
                0 -20 Td
                (This line contains algorithmic optimization and benchmark details.) Tj
                0 -20 Td
                (SearchTokenPage{pNum} appears cleanly in selectable text.) Tj
                ET
                """.Replace("\r\n", "\n");

            var streamBytes = Encoding.ASCII.GetBytes(streamText);
            var contentId = AddObj($"<< /Length {streamBytes.Length} >>\nstream\n{streamText}\nendstream");
            pageIds[i] = AddObj(
                $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 612 792] " +
                $"/Resources << /Font << /F1 {fontId} 0 R >> >> /Contents {contentId} 0 R >>");
        }

        var kids = string.Join(" ", pageIds.Select(id => $"{id} 0 R"));
        objects[pagesId - 1] = Encoding.ASCII.GetBytes(
            $"<< /Type /Pages /Kids [{kids}] /Count {pageCount} >>");

        var outlineRef = "";
        if (includeOutline && pageCount >= 3)
        {
            // Build a 2-level outline:
            //   Chapter 1 (page 1)
            //     Section 1.1 (page 2)
            //   Chapter 2 (middle page)
            //   Appendix (last page)
            var midIdx = pageCount / 2;
            var lastIdx = pageCount - 1;

            var outlinesId = AddObj(""); // placeholder
            var ch1Id = AddObj("");
            var sec11Id = AddObj("");
            var ch2Id = AddObj("");
            var appId = AddObj("");

            objects[outlinesId - 1] = Encoding.ASCII.GetBytes(
                $"<< /Type /Outlines /First {ch1Id} 0 R /Last {appId} 0 R /Count 4 >>");

            objects[ch1Id - 1] = Encoding.ASCII.GetBytes(
                $"<< /Title (Chapter 1: Intro) /Parent {outlinesId} 0 R /Next {ch2Id} 0 R " +
                $"/First {sec11Id} 0 R /Last {sec11Id} 0 R /Count 1 /Dest [{pageIds[0]} 0 R /XYZ 0 792 0] >>");

            objects[sec11Id - 1] = Encoding.ASCII.GetBytes(
                $"<< /Title (Section 1.1: Engine) /Parent {ch1Id} 0 R " +
                $"/Dest [{pageIds[1]} 0 R /XYZ 0 700 0] >>");

            objects[ch2Id - 1] = Encoding.ASCII.GetBytes(
                $"<< /Title (Chapter 2: Scaling) /Parent {outlinesId} 0 R /Prev {ch1Id} 0 R /Next {appId} 0 R " +
                $"/Dest [{pageIds[midIdx]} 0 R /XYZ 0 760 0] >>");

            objects[appId - 1] = Encoding.ASCII.GetBytes(
                $"<< /Title (Appendix) /Parent {outlinesId} 0 R /Prev {ch2Id} 0 R " +
                $"/Dest [{pageIds[lastIdx]} 0 R /XYZ 0 760 0] >>");

            outlineRef = $" /Outlines {outlinesId} 0 R";
        }

        objects[catalogId - 1] = Encoding.ASCII.GetBytes(
            $"<< /Type /Catalog /Pages {pagesId} 0 R{outlineRef} >>");

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var ms = new MemoryStream();
        void WriteAscii(string s)
        {
            var b = Encoding.ASCII.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        WriteAscii("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
        var offsets = new long[objects.Count + 1];

        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = ms.Position;
            WriteAscii($"{i + 1} 0 obj\n");
            ms.Write(objects[i], 0, objects[i].Length);
            WriteAscii("\nendobj\n");
        }

        var xrefPos = ms.Position;
        WriteAscii($"xref\n0 {objects.Count + 1}\n");
        WriteAscii("0000000000 65535 f \n");
        for (var i = 1; i <= objects.Count; i++)
        {
            WriteAscii(offsets[i].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        }

        WriteAscii($"trailer\n<< /Size {objects.Count + 1} /Root {catalogId} 0 R >>\n");
        WriteAscii($"startxref\n{xrefPos}\n%%EOF\n");

        File.WriteAllBytes(outputPath, ms.ToArray());
    }
}
