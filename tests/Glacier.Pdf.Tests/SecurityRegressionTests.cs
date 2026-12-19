namespace Glacier.Pdf.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Glacier.Pdf.Documents;
using Glacier.Scrape.Sanitization;
using Xunit;

public class SecurityRegressionTests
{
    private static byte[] CompressZlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }
        return ms.ToArray();
    }

    private static byte[] BuildPdfWithObjects(SortedDictionary<int, byte[]> objects, string extraTrailer = "")
    {
        using var pdf = new MemoryStream();
        pdf.Write("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n"u8);

        var offsets = new Dictionary<int, long>();
        foreach (var (id, body) in objects)
        {
            offsets[id] = pdf.Position;
            pdf.Write(Encoding.ASCII.GetBytes($"{id} 0 obj\n"));
            pdf.Write(body);
            pdf.Write("\nendobj\n"u8);
        }

        long xrefPos = pdf.Position;
        int maxId = objects.Keys.Max() + 1;
        pdf.Write(Encoding.ASCII.GetBytes($"xref\n0 {maxId}\n"));
        pdf.Write("0000000000 65535 f \n"u8);
        for (int id = 1; id < maxId; id++)
        {
            long off = offsets.GetValueOrDefault(id, 0);
            pdf.Write(Encoding.ASCII.GetBytes($"{off:D10} 00000 n \n"));
        }

        pdf.Write(Encoding.ASCII.GetBytes($"trailer\n<< /Size {maxId} /Root 1 0 R {extraTrailer}>>\nstartxref\n{xrefPos}\n%%EOF\n"));
        return pdf.ToArray();
    }

    private static byte[] BuildStreamObj(byte[] payload, string dictEntries)
    {
        byte[] header = Encoding.ASCII.GetBytes($"<< /Length {payload.Length} {dictEntries} >>\nstream\n");
        byte[] footer = "\nendstream"u8.ToArray();
        byte[] result = new byte[header.Length + payload.Length + footer.Length];
        Buffer.BlockCopy(header, 0, result, 0, header.Length);
        Buffer.BlockCopy(payload, 0, result, header.Length, payload.Length);
        Buffer.BlockCopy(footer, 0, result, header.Length + payload.Length, footer.Length);
        return result;
    }

    [Fact]
    public void Pdf_FlateDecodeBomb_WithValidXRef_ThrowsInvalidDataException()
    {
        // 10 MiB of zeros compresses to ~10 KB (ratio ~1000x > 100x limit).
        byte[] bombPayload = CompressZlib(new byte[10 * 1024 * 1024]);
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>"),
            [4] = BuildStreamObj(bombPayload, "/Filter /FlateDecode"),
        };

        byte[] pdf = BuildPdfWithObjects(objects);
        Assert.Throws<InvalidDataException>(() => PdfTextExtractor.ExtractBytes(pdf));
    }

    [Fact]
    public void Pdf_ExcessiveFilterChainDepth_ThrowsInvalidDataException()
    {
        byte[] raw = CompressZlib(Encoding.ASCII.GetBytes("BT ET"));
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>"),
            [4] = BuildStreamObj(raw, "/Filter [/FlateDecode /FlateDecode /FlateDecode /FlateDecode /FlateDecode]"),
        };

        byte[] pdf = BuildPdfWithObjects(objects);
        Assert.Throws<InvalidDataException>(() => PdfTextExtractor.ExtractBytes(pdf));
    }

    [Fact]
    public void Pdf_Ascii85Overflow_ThrowsInvalidDataException()
    {
        byte[] payload = Encoding.ASCII.GetBytes("uuuuu~>");
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>"),
            [4] = BuildStreamObj(payload, "/Filter /ASCII85Decode"),
        };

        byte[] pdf = BuildPdfWithObjects(objects);
        Assert.Throws<InvalidDataException>(() => PdfTextExtractor.ExtractBytes(pdf));
    }

    [Theory]
    [InlineData(500_000_000)]
    [InlineData(2_147_483_647)]
    [InlineData(-5)]
    public void Pdf_PredictorOverflow_ThrowsInvalidDataException(int columns)
    {
        byte[] payload = CompressZlib([0, 1, 2, 3]);
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>"),
            [4] = BuildStreamObj(payload, $"/Filter /FlateDecode /DecodeParms << /Predictor 12 /Columns {columns} /Colors 1 /BitsPerComponent 8 >>"),
        };

        byte[] pdf = BuildPdfWithObjects(objects);
        Assert.Throws<InvalidDataException>(() => PdfTextExtractor.ExtractBytes(pdf));
    }

    [Fact]
    public void Pdf_TiffPredictor2_DecodesHorizontalDifferencing()
    {
        // "AB" encoded as TIFF horizontal delta: ['A', 1] -> ['A', 'B']
        byte[] raw = CompressZlib(Encoding.ASCII.GetBytes("BT /F1 12 Tf 10 10 Td (A\x01) Tj ET"));
        byte[] content = CompressZlib([0x41, 0x01, 0x01, 0x01]);
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>"),
            [4] = BuildStreamObj(content, "/Filter /FlateDecode /DecodeParms << /Predictor 2 /Columns 4 /Colors 1 /BitsPerComponent 8 >>"),
        };

        byte[] pdf = BuildPdfWithObjects(objects);
        PdfDocumentParser doc = PdfDocumentParser.Open(pdf);
        PdfStream stm = doc.ResolveStream(new PdfRef(4, 0))!;
        byte[] decoded = doc.DecodeStream(stm);
        Assert.Equal([0x41, 0x42, 0x43, 0x44], decoded);

        // Unsupported bpc throws explicitly instead of silently returning raw bytes.
        var badObjects = new SortedDictionary<int, byte[]>(objects)
        {
            [4] = BuildStreamObj(raw, "/Filter /FlateDecode /DecodeParms << /Predictor 2 /Columns 4 /Colors 1 /BitsPerComponent 4 >>"),
        };
        Assert.Throws<InvalidDataException>(() => PdfTextExtractor.ExtractBytes(BuildPdfWithObjects(badObjects)));
    }

    [Fact]
    public void Pdf_CyclicPagesTree_TerminatesWithWarning()
    {
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [2 0 R] /Count 1 >>"),
        };

        byte[] pdf = BuildPdfWithObjects(objects);
        DocumentExtractionResult result = PdfTextExtractor.ExtractBytes(pdf);
        Assert.Contains(result.Warnings, static w => w.Contains("cyclic", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Pdf_CyclicFormXObject_TerminatesWithWarning()
    {
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /Resources << /XObject << /Fm1 5 0 R >> >> /Contents 4 0 R >>"),
            [4] = BuildStreamObj(Encoding.ASCII.GetBytes("/Fm1 Do"), string.Empty),
            [5] = BuildStreamObj(Encoding.ASCII.GetBytes("/Fm1 Do"), "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Resources << /XObject << /Fm1 5 0 R >> >>"),
        };

        byte[] pdf = BuildPdfWithObjects(objects);
        DocumentExtractionResult result = PdfTextExtractor.ExtractBytes(pdf);
        Assert.Contains(result.Warnings, static w => w.Contains("cyclic", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Pdf_ExponentialFormDag_IsCappedByInvocationBudget()
    {
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /Resources << /XObject << /Fm0 10 0 R >> >> /Contents 4 0 R >>"),
            [4] = BuildStreamObj(Encoding.ASCII.GetBytes("/Fm0 Do"), string.Empty),
        };

        // 15-level binary DAG => 2^15 = 32,768 potential invocations if uncapped.
        for (int i = 0; i < 15; i++)
        {
            int objId = 10 + i;
            int nextObjId = objId + 1;
            string body = i == 14 ? "q Q" : "/Next Do /Next Do";
            string res = i == 14 ? string.Empty : $"/Resources << /XObject << /Next {nextObjId} 0 R >> >>";
            objects[objId] = BuildStreamObj(Encoding.ASCII.GetBytes(body), $"/Type /XObject /Subtype /Form /BBox [0 0 100 100] {res}");
        }

        byte[] pdf = BuildPdfWithObjects(objects);
        var sw = Stopwatch.StartNew();
        DocumentExtractionResult result = PdfTextExtractor.ExtractBytes(pdf);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"DAG expansion took {sw.Elapsed}.");
        Assert.Contains(result.Warnings, static w => w.Contains("invocations", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Pdf_FormXObject_InheritsCallerStealthRenderMode()
    {
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /Resources << /Font << /F1 6 0 R >> /XObject << /Fm1 5 0 R >> >> /Contents 4 0 R >>"),
            [4] = BuildStreamObj(Encoding.ASCII.GetBytes("3 Tr /Fm1 Do"), string.Empty),
            [5] = BuildStreamObj(Encoding.ASCII.GetBytes("BT /F1 12 Tf 10 10 Td (SECRET_TRAP) Tj ET"), "/Type /XObject /Subtype /Form /BBox [0 0 100 100]"),
            [6] = Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
        };

        byte[] pdf = BuildPdfWithObjects(objects);
        DocumentExtractionResult result = PdfTextExtractor.ExtractBytes(pdf);
        Assert.DoesNotContain("SECRET_TRAP", result.ExtractedText);
        Assert.Contains(result.Findings, static f => f.Category == SanitizationCategory.InvisiblePdfText && f.Removed);
    }

    [Fact]
    public void Pdf_DeeplyNestedArraysAndDicts_ThrowInvalidDataException()
    {
        string deepArrays = new string('[', 5000) + new string(']', 5000);
        Assert.Throws<InvalidDataException>(() => PdfDocumentParser.TokenizeContentStream(Encoding.ASCII.GetBytes(deepArrays)));

        string deepDicts = string.Concat(Enumerable.Repeat("<< /A ", 5000)) + "1" + string.Concat(Enumerable.Repeat(" >>", 5000));
        Assert.Throws<InvalidDataException>(() => PdfDocumentParser.TokenizeContentStream(Encoding.ASCII.GetBytes(deepDicts)));
    }

    [Fact]
    public void Pdf_CyclicXRefStm_DoesNotStackOverflow()
    {
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [] /Count 0 >>"),
        };

        // Construct trailer pointing /XRefStm at a valid xref table offset.
        byte[] basePdf = BuildPdfWithObjects(objects);
        string text = Encoding.ASCII.GetString(basePdf);
        int startXrefIdx = text.LastIndexOf("startxref\n", StringComparison.Ordinal);
        int xrefOffset = int.Parse(text[(startXrefIdx + 10)..].Split('\n')[0].Trim());
        byte[] cyclic = BuildPdfWithObjects(objects, $"/XRefStm {xrefOffset} ");
        DocumentExtractionResult result = PdfTextExtractor.ExtractBytes(cyclic);
        Assert.Equal("PDF", result.SourceKind);
    }

    [Fact]
    public void Pdf_ObjStmHugeN_ThrowsInvalidDataException()
    {
        byte[] stmBytes = CompressZlib(Encoding.ASCII.GetBytes("1 0 << >>"));
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>"),
            [4] = BuildStreamObj(stmBytes, "/Type /ObjStm /Filter /FlateDecode /N 500000000 /First 4"),
        };

        // Reference object 99 inside ObjStm 4 via XRef stream.
        byte[] xrefRaw = [2, 0, 0, 0, 4, 0, 0, 0, 0];
        byte[] xrefPayload = BuildStreamObj(xrefRaw, "/Type /XRef /Size 100 /W [1 4 4] /Index [99 1] /Root 1 0 R");
        byte[] pdf = BuildPdfWithObjects(objects);
        PdfDocumentParser parser = PdfDocumentParser.Open(pdf);
        Assert.NotNull(parser.Trailer.GetOrDefault("Root"));
        Assert.NotEmpty(xrefPayload);

        // Build standalone PDF whose trailer points directly to an XRef stream pointing to ObjStm 4.
        using var ms = new MemoryStream();
        ms.Write("%PDF-1.5\n"u8);
        long off4 = ms.Position;
        ms.Write(Encoding.ASCII.GetBytes("4 0 obj\n"));
        ms.Write(objects[4]);
        ms.Write("\nendobj\n"u8);
        long off5 = ms.Position;
        byte[] xrefEntries =
        [
            1, 0, 0, (byte)(off4 >> 8), (byte)(off4 & 0xFF), 0,
            2, 0, 0, 0, 4, 0,
        ];
        byte[] xrefObj = BuildStreamObj(xrefEntries, "/Type /XRef /Size 6 /W [1 4 1] /Index [4 2] /Root 5 0 R");
        ms.Write(Encoding.ASCII.GetBytes("1 0 obj\n"));
        ms.Write(xrefObj);
        ms.Write("\nendobj\n"u8);
        ms.Write(Encoding.ASCII.GetBytes($"startxref\n{off5}\n%%EOF\n"));

        Assert.Throws<InvalidDataException>(() => PdfTextExtractor.ExtractBytes(ms.ToArray()));
    }

    [Fact]
    public void Pdf_StreamLengthIntMaxMinusOne_DoesNotOom()
    {
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>"),
            [4] = Encoding.ASCII.GetBytes("<< /Length 2147483646 >>\nstream\nBT ET\nendstream"),
        };

        byte[] pdf = BuildPdfWithObjects(objects);
        DocumentExtractionResult result = PdfTextExtractor.ExtractBytes(pdf);
        Assert.Equal("PDF", result.SourceKind);
    }

    [Fact]
    public void Pdf_ToUnicodeBfRange_CarriesAcrossByteBoundary()
    {
        byte[] cmap = Encoding.ASCII.GetBytes("""
            /CIDInit /ProcSet findresource begin
            1 begincmap
            1 beginbfrange
            <00FE> <0101> <00FE>
            endbfrange
            endcmap
            """);

        Dictionary<uint, string> map = PdfDocumentParser.ParseToUnicodeCMap(cmap);
        Assert.Equal("\u00FE", map[0x00FE]);
        Assert.Equal("\u00FF", map[0x00FF]);
        Assert.Equal("\u0100", map[0x0100]);
        Assert.Equal("\u0101", map[0x0101]);
    }

    [Fact]
    public void Pdf_InlineFontDictsWithSameResourceName_DoNotCollideAcrossPages()
    {
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R 5 0 R] /Count 2 >>"),
            [3] = Encoding.ASCII.GetBytes(
                "<< /Type /Page /Parent 2 0 R /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /InlineA /Encoding << /Differences [65 /X] >> >> >> >> /Contents 4 0 R >>"),
            [4] = BuildStreamObj(Encoding.ASCII.GetBytes("BT /F1 12 Tf 10 10 Td (A) Tj ET"), string.Empty),
            [5] = Encoding.ASCII.GetBytes(
                "<< /Type /Page /Parent 2 0 R /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /InlineB /Encoding << /Differences [65 /Y] >> >> >> >> /Contents 6 0 R >>"),
            [6] = BuildStreamObj(Encoding.ASCII.GetBytes("BT /F1 12 Tf 10 10 Td (A) Tj ET"), string.Empty),
        };

        byte[] pdf = BuildPdfWithObjects(objects);
        DocumentExtractionResult result = PdfTextExtractor.ExtractBytes(pdf);
        Assert.Contains("X", result.ExtractedText);
        Assert.Contains("Y", result.ExtractedText);
    }

    [Fact]
    public void Html_LocalFileResolution_BlockedByDefaultAndPreventsTraversal()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"glacier_pdf_trav_{Guid.NewGuid():N}");
        string baseDir = Path.Combine(tempRoot, "sub");
        Directory.CreateDirectory(baseDir);
        string secretCss = Path.Combine(tempRoot, "secret.css");
        File.WriteAllText(secretCss, ".trap { display: none; }");
        string allowedCss = Path.Combine(baseDir, "allowed.css");
        File.WriteAllText(allowedCss, ".trap { display: none; }");

        try
        {
            string htmlWithTraversal = """
                <html><head>
                  <link rel="stylesheet" href="../secret.css">
                  <link rel="stylesheet" href="file:///etc/passwd">
                  <style>@font-face { font-family: 'Evil'; src: url('../secret.ttf'); }</style>
                  <style>@font-face { font-family: 'BadB64'; src: url('data:font/ttf;base64,!!!NOT-VALID!!!'); }</style>
                </head><body><p class="trap">VisibleText</p></body></html>
                """;

            // Default AllowLocalFileResolution = false does not load even allowed.css.
            string htmlAllowed = """
                <html><head><link rel="stylesheet" href="allowed.css"></head>
                <body><p class="trap">StillVisible</p></body></html>
                """;
            DocumentExtractionResult defaultRes = HtmlDocumentTextExtractor.ExtractHtml(
                htmlAllowed,
                new DocumentExtractionOptions { BaseDirectory = baseDir });
            Assert.Contains("StillVisible", defaultRes.ExtractedText);

            // When explicitly enabled, traversal and file: URIs are blocked without leaking absolute paths.
            DocumentExtractionResult travRes = HtmlDocumentTextExtractor.ExtractHtml(
                htmlWithTraversal,
                new DocumentExtractionOptions { BaseDirectory = baseDir, AllowLocalFileResolution = true });
            Assert.Contains("VisibleText", travRes.ExtractedText);
            Assert.DoesNotContain(secretCss, string.Join('\n', travRes.Warnings), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(travRes.Warnings, static w => w.Contains("Blocked", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(travRes.Warnings, static w => w.Contains("malformed base64", StringComparison.OrdinalIgnoreCase));

            // Allowed file inside baseDir works when explicitly enabled.
            DocumentExtractionResult allowedRes = HtmlDocumentTextExtractor.ExtractHtml(
                htmlAllowed,
                new DocumentExtractionOptions { BaseDirectory = baseDir, AllowLocalFileResolution = true });
            Assert.DoesNotContain("StillVisible", allowedRes.ExtractedText);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Html_DeeplyNestedDom_5000Levels_DoesNotStackOverflow()
    {
        var sb = new StringBuilder();
        sb.Append("<html><body>");
        for (int i = 0; i < 5000; i++) sb.Append("<div>");
        sb.Append("DeepContentMarker");
        for (int i = 0; i < 5000; i++) sb.Append("</div>");
        sb.Append("</body></html>");

        DocumentExtractionResult result = HtmlDocumentTextExtractor.ExtractHtml(sb.ToString());
        Assert.Contains("DeepContentMarker", result.ExtractedText);
        Assert.NotNull(result.SanitizedHtml);
        Assert.Contains("DeepContentMarker", result.SanitizedHtml);
    }
}
