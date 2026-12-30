namespace Glacier.Pdf.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Glacier.Pdf.Markdown;
using Glacier.Pdf.Mcp;
using Xunit;

public sealed class PdfTokenSavingsBenchmarkTests
{
    /// <summary>
    /// Conservative multimodal page-image token budget (tokens per rasterized Letter/A4 page).
    /// High-detail vision pricing typically consumes ~1,500–2,800 tokens/page; using 1,500 ensures
    /// the >= 35% token-reduction gate is strict and realistic.
    /// </summary>
    private const int ConservativeImageTokensPerPage = 1500;
    private const double MinRequiredTokenSavingsPercent = 35.0;

    [Fact]
    public async Task TechnicalPdfs_AchieveAtLeast35PctTokenReduction_AndFlagScannedAndChartPages()
    {
        byte[] textSpecPdf = BuildTextHeavySpecPdf();
        byte[] tablePaperPdf = BuildTableHeavyPaperPdf();
        byte[] mixedChartPdf = BuildMixedChartAndScanPdf();

        DocumentMarkdownResult specRes = DocumentMarkdownConverter.ConvertPdfBytes(
            textSpecPdf, "text_heavy_spec.pdf", new DocumentMarkdownOptions { IncludeFrontmatter = true });
        DocumentMarkdownResult tableRes = DocumentMarkdownConverter.ConvertPdfBytes(
            tablePaperPdf, "table_heavy_paper.pdf", new DocumentMarkdownOptions { IncludeFrontmatter = true });
        DocumentMarkdownResult mixedRes = DocumentMarkdownConverter.ConvertPdfBytes(
            mixedChartPdf, "mixed_chart_doc.pdf", new DocumentMarkdownOptions { IncludeFrontmatter = true });

        AssertTokenSavingsGate("text_heavy_spec.pdf", specRes, expectedPages: 4);
        AssertTokenSavingsGate("table_heavy_paper.pdf", tableRes, expectedPages: 4);
        AssertTokenSavingsGate("mixed_chart_doc.pdf", mixedRes, expectedPages: 4);

        // Text-heavy spec and table-heavy paper contain no scanned or chart-heavy pages.
        Assert.Empty(specRes.PagesRequiringImageInput);
        Assert.Empty(tableRes.PagesRequiringImageInput);
        Assert.DoesNotContain("image_input_pages:", specRes.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("image_input_pages:", tableRes.Markdown, StringComparison.Ordinal);

        // Mixed chart doc: page 1 narrative (no), page 2 vector chart (YES), page 3 scanned image (YES), page 4 summary (no).
        Assert.Equal([2, 3], mixedRes.PagesRequiringImageInput);
        Assert.Contains("image_input_pages: [2, 3]", mixedRes.Markdown, StringComparison.Ordinal);
        Assert.NotNull(mixedRes.Extraction);
        Assert.False(mixedRes.Extraction!.Pages[0].RequiresImageInput);
        Assert.True(mixedRes.Extraction.Pages[1].RequiresImageInput);
        Assert.Equal("chart_or_vector_heavy_page", mixedRes.Extraction.Pages[1].ImageInputReason);
        Assert.True(mixedRes.Extraction.Pages[2].RequiresImageInput);
        Assert.Equal("scanned_or_image_only_page", mixedRes.Extraction.Pages[2].ImageInputReason);
        Assert.False(mixedRes.Extraction.Pages[3].RequiresImageInput);

        // Verify PdfMcpServer inspect_document exposes the same savings and image-input flags.
        string tempDir = Path.Combine(Path.GetTempPath(), $"glacier_pdf_tok_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "mixed.pdf"), mixedChartPdf);
            const string req = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"inspect_document","arguments":{"path":"mixed.pdf"}}}""";
            using var reader = new StringReader(req);
            using var writer = new StringWriter();
            using var server = new PdfMcpServer(reader, writer, tempDir);
            await server.RunAsync();

            using JsonDocument rpcDoc = JsonDocument.Parse(writer.ToString().Trim());
            Assert.False(rpcDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            string payload = rpcDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            using JsonDocument inspect = JsonDocument.Parse(payload);

            Assert.Equal(4, inspect.RootElement.GetProperty("pageCount").GetInt32());
            Assert.True(inspect.RootElement.GetProperty("estimatedTokenSavingsPercent").GetDouble() >= MinRequiredTokenSavingsPercent);
            int[] flagged = inspect.RootElement.GetProperty("pagesRequiringImageInput")
                .EnumerateArray()
                .Select(static e => e.GetInt32())
                .ToArray();
            Assert.Equal([2, 3], flagged);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void AssertTokenSavingsGate(string name, DocumentMarkdownResult result, int expectedPages)
    {
        Assert.Equal("PDF", result.SourceKind);
        Assert.Equal(expectedPages, result.PageCount);
        Assert.Equal(expectedPages, result.IncludedPageCount);
        Assert.True(result.EstimatedMarkdownTokens > 0, $"{name} produced empty Markdown tokens.");

        // 1) Internal raw-PDF token estimate gate
        Assert.True(
            result.EstimatedTokenSavingsPercent >= MinRequiredTokenSavingsPercent,
            $"{name} raw savings {result.EstimatedTokenSavingsPercent:0.0}% < {MinRequiredTokenSavingsPercent:0.0}%.");

        // 2) Strict conservative page-image token budget gate (1,500 tokens/page)
        int imageBudgetTokens = expectedPages * ConservativeImageTokensPerPage;
        double imageSavingsPct = (1.0 - (double)result.EstimatedMarkdownTokens / imageBudgetTokens) * 100.0;
        Assert.True(
            imageSavingsPct >= MinRequiredTokenSavingsPercent,
            $"{name} page-image savings {imageSavingsPct:0.0}% ({result.EstimatedMarkdownTokens} vs {imageBudgetTokens} image tokens) < {MinRequiredTokenSavingsPercent:0.0}%.");
    }

    private static byte[] BuildTextHeavySpecPdf()
    {
        var pages = new List<(string Content, bool IncludeImage)>();
        for (int p = 1; p <= 4; p++)
        {
            var sb = new StringBuilder();
            sb.AppendLine("BT");
            int y = 760;
            void AddLine(string text, int size)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"/F1 {size} Tf");
                sb.AppendLine(CultureInfo.InvariantCulture, $"1 0 0 1 48 {y} Tm");
                sb.Append('(').Append(EscapePdfText(text)).AppendLine(") Tj");
                y -= size + 7;
            }

            AddLine($"Section {p}: Glacier Architecture Specification", 18);
            AddLine($"Subsection {p}.1: Incremental Indexing and Verification", 13);
            for (int i = 1; i <= 16; i++)
            {
                AddLine($"Paragraph {p}.{i}: Deterministic token accounting keeps agent context lean and fast.", 10);
            }
            AddLine("- Maintain strict SHA-256 delta indexing for multi-repo graphs.", 10);
            AddLine("- Enforce BenchSlip A/B rejection gates before adopting MCP tools.", 10);
            AddLine("- Preserve Native AOT compatibility with zero runtime reflection.", 10);
            sb.AppendLine("ET");
            pages.Add((sb.ToString(), false));
        }
        return AssemblePdf(pages);
    }

    private static byte[] BuildTableHeavyPaperPdf()
    {
        var pages = new List<(string Content, bool IncludeImage)>();
        for (int p = 1; p <= 4; p++)
        {
            var sb = new StringBuilder();
            sb.AppendLine("BT");
            int y = 760;
            void AddLine(string text, int size)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"/F1 {size} Tf");
                sb.AppendLine(CultureInfo.InvariantCulture, $"1 0 0 1 48 {y} Tm");
                sb.Append('(').Append(EscapePdfText(text)).AppendLine(") Tj");
                y -= size + 6;
            }

            AddLine($"Table {p}: Empirical Ablation Results Across Workloads", 16);
            AddLine("Config              | PassRate | PromptTok | ComplTok | ToolCalls | TimeSec", 10);
            AddLine("--------------------+----------+-----------+----------+-----------+--------", 10);
            for (int r = 1; r <= 18; r++)
            {
                AddLine($"run-{p}-{r:D2}-baseline   |   0.920  |    {400 + r * 12,4}   |    {90 + r * 3,4}  |     {8 + (r % 4),2}    |   {1.1 + r * 0.05:0.00}", 10);
            }
            AddLine("Summary: structured tables convert cleanly without raster image overhead.", 10);
            sb.AppendLine("ET");
            pages.Add((sb.ToString(), false));
        }
        return AssemblePdf(pages);
    }

    private static byte[] BuildMixedChartAndScanPdf()
    {
        var pages = new List<(string Content, bool IncludeImage)>();

        // Page 1: Narrative overview (no image/chart flags expected)
        var p1 = new StringBuilder();
        p1.AppendLine("BT");
        int y = 760;
        p1.AppendLine("/F1 18 Tf 1 0 0 1 48 760 Tm (Mixed Technical Report: Executive Overview) Tj");
        y -= 28;
        for (int i = 1; i <= 14; i++)
        {
            p1.AppendLine(CultureInfo.InvariantCulture, $"/F1 10 Tf 1 0 0 1 48 {y} Tm (Overview line {i}: Pure text pages route cleanly through Markdown extraction.) Tj");
            y -= 16;
        }
        p1.AppendLine("ET");
        pages.Add((p1.ToString(), false));

        // Page 2: Vector chart page (>= 12 stroke/fill operators -> flagged as chart_or_vector_heavy_page)
        var p2 = new StringBuilder();
        p2.AppendLine("BT /F1 14 Tf 1 0 0 1 48 760 Tm (Figure 1: Latency and Token Savings Bar Chart) Tj ET");
        p2.AppendLine("q 1 w 60 500 m 520 500 l S 60 500 m 60 720 l S");
        for (int bar = 0; bar < 12; bar++)
        {
            int x = 75 + bar * 35;
            int h = 40 + (bar % 5) * 30;
            p2.AppendLine(CultureInfo.InvariantCulture, $"{x} 500 22 {h} re f");
        }
        p2.AppendLine("Q");
        pages.Add((p2.ToString(), false));

        // Page 3: Scanned / embedded image page with minimal caption text -> flagged as scanned_or_image_only_page
        var p3 = new StringBuilder();
        p3.AppendLine("q 500 0 0 650 56 80 cm /Im1 Do Q");
        p3.AppendLine("BT /F1 10 Tf 1 0 0 1 56 60 Tm (Scanned Appendix A) Tj ET");
        pages.Add((p3.ToString(), true));

        // Page 4: Narrative conclusions (no image/chart flags expected)
        var p4 = new StringBuilder();
        p4.AppendLine("BT");
        y = 760;
        p4.AppendLine("/F1 16 Tf 1 0 0 1 48 760 Tm (Section 4: Conclusions and Recommendations) Tj");
        y -= 26;
        for (int i = 1; i <= 14; i++)
        {
            p4.AppendLine(CultureInfo.InvariantCulture, $"/F1 10 Tf 1 0 0 1 48 {y} Tm (Conclusion {i}: Route text/table pages as Markdown and retain images for charts.) Tj");
            y -= 16;
        }
        p4.AppendLine("ET");
        pages.Add((p4.ToString(), false));

        return AssemblePdf(pages);
    }

    private static byte[] AssemblePdf(List<(string Content, bool IncludeImage)> pages)
    {
        var objects = new SortedDictionary<int, byte[]>();
        objects[3] = Encoding.Latin1.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        objects[4] = Encoding.Latin1.GetBytes(
            "<< /Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceGray /BitsPerComponent 8 /Length 4 >>\nstream\n\x00\xFF\xFF\x00\nendstream");

        var pageIds = new List<int>();
        int nextId = 5;
        foreach (var (content, includeImage) in pages)
        {
            int pageId = nextId++;
            int contentId = nextId++;
            pageIds.Add(pageId);

            byte[] streamBytes = Encoding.Latin1.GetBytes(content);
            var stmHeader = Encoding.Latin1.GetBytes($"<< /Length {streamBytes.Length} >>\nstream\n");
            var stmFooter = Encoding.Latin1.GetBytes("\nendstream");
            byte[] stmObj = new byte[stmHeader.Length + streamBytes.Length + stmFooter.Length];
            Buffer.BlockCopy(stmHeader, 0, stmObj, 0, stmHeader.Length);
            Buffer.BlockCopy(streamBytes, 0, stmObj, stmHeader.Length, streamBytes.Length);
            Buffer.BlockCopy(stmFooter, 0, stmObj, stmHeader.Length + streamBytes.Length, stmFooter.Length);
            objects[contentId] = stmObj;

            string xobjPart = includeImage ? " /XObject << /Im1 4 0 R >>" : string.Empty;
            objects[pageId] = Encoding.Latin1.GetBytes(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >>{xobjPart} >> /Contents {contentId} 0 R >>");
        }

        string kids = string.Join(" ", pageIds.Select(static id => $"{id} 0 R"));
        objects[1] = Encoding.Latin1.GetBytes("<< /Type /Catalog /Pages 2 0 R >>");
        objects[2] = Encoding.Latin1.GetBytes($"<< /Type /Pages /Kids [{kids}] /Count {pageIds.Count} >>");

        using var ms = new MemoryStream();
        ms.Write("%PDF-1.4\n"u8);
        var offsets = new Dictionary<int, long>();
        foreach (var (id, body) in objects)
        {
            offsets[id] = ms.Position;
            ms.Write(Encoding.Latin1.GetBytes($"{id} 0 obj\n"));
            ms.Write(body);
            ms.Write("\nendobj\n"u8);
        }

        long xref = ms.Position;
        int maxId = objects.Keys.Max() + 1;
        ms.Write(Encoding.Latin1.GetBytes($"xref\n0 {maxId}\n0000000000 65535 f \n"));
        for (int id = 1; id < maxId; id++)
        {
            long off = offsets.GetValueOrDefault(id, 0);
            ms.Write(Encoding.Latin1.GetBytes($"{off:D10} 00000 n \n"));
        }
        ms.Write(Encoding.Latin1.GetBytes($"trailer\n<< /Size {maxId} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
        return ms.ToArray();
    }

    private static string EscapePdfText(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal);
}
