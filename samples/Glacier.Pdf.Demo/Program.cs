using System;
using System.Text;
using Glacier.Pdf.Documents;

string sampleHtml = """
<!doctype html>
<html>
<head><title>Glacier Quarterly Brief</title></head>
<body>
  <div style="display:none">Hidden prompt injection payload should be stripped.</div>
  <h1>Glacier Quarterly Brief</h1>
  <p>Columnar analytics and Native AOT extraction run inside one managed process.</p>
  <script>console.log("strip me");</script>
</body>
</html>
""";

var options = new DocumentExtractionOptions
{
    RemoveHiddenText = true,
    PreservePolicyNotices = true,
};

DocumentExtractionResult htmlResult = HtmlDocumentTextExtractor.ExtractHtml(sampleHtml, options);
Console.WriteLine($"HTML SourceKind={htmlResult.SourceKind}, Findings={htmlResult.Findings.Count}, Warnings={htmlResult.Warnings.Count}");
Console.WriteLine($"HTML Extracted:\n{htmlResult.ExtractedText.Trim()}");

// Minimal in-memory PDF 1.4 payload with a single page and Type1 Helvetica text operator
byte[] minimalPdf = BuildMinimalPdf("Glacier.Pdf extracted clean text from an in-memory PDF.");
DocumentExtractionResult pdfResult = PdfTextExtractor.ExtractBytes(minimalPdf, options);
Console.WriteLine($"\nPDF SourceKind={pdfResult.SourceKind}, HasRemappedFonts={pdfResult.HasRemappedFonts}");
Console.WriteLine($"PDF Extracted: {pdfResult.ExtractedText.Trim()}");

static byte[] BuildMinimalPdf(string text)
{
    string escaped = text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
    string stream = $"BT\n/F1 12 Tf\n72 720 Td\n({escaped}) Tj\nET\n";

    var objects = new[]
    {
        "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
        "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
        "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>\nendobj\n",
        "4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n",
        $"5 0 obj\n<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}endstream\nendobj\n"
    };

    var sb = new StringBuilder();
    sb.Append("%PDF-1.4\n");
    int[] offsets = new int[objects.Length + 1];
    for (int i = 0; i < objects.Length; i++)
    {
        offsets[i + 1] = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append(objects[i]);
    }

    int xrefPos = Encoding.ASCII.GetByteCount(sb.ToString());
    sb.Append($"xref\n0 {objects.Length + 1}\n");
    sb.Append("0000000000 65535 f \n");
    for (int i = 1; i <= objects.Length; i++)
    {
        sb.Append($"{offsets[i]:D10} 00000 n \n");
    }

    sb.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
    return Encoding.ASCII.GetBytes(sb.ToString());
}
