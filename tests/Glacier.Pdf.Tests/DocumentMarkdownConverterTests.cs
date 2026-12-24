namespace Glacier.Pdf.Tests;

using System;
using System.IO;
using System.Text;
using Glacier.Pdf.Documents;
using Glacier.Pdf.Markdown;
using Glacier.Pdf.Tests.Fixtures;
using Xunit;

public class DocumentMarkdownConverterTests
{
    [Fact]
    public void ConvertPdfBytes_MultiPage_ProducesPageHeadersAndSupportsRangeSlicing()
    {
        byte[] cour = File.ReadAllBytes(TestFontResolver.RequirePrimaryMonospacePath());
        byte[] pdf = TestDocumentFixtureBuilder.BuildNormalPdf(
            cour,
            "Page one alpha.\fPage two beta.\fPage three gamma.");

        DocumentMarkdownResult full = DocumentMarkdownConverter.ConvertPdfBytes(
            pdf,
            "sample.pdf",
            new DocumentMarkdownOptions { IncludeFrontmatter = true, IncludePageHeaders = true });

        Assert.Equal("PDF", full.SourceKind);
        Assert.Equal(3, full.PageCount);
        Assert.Equal(3, full.IncludedPageCount);
        Assert.Contains("source: \"sample.pdf\"", full.Markdown);
        Assert.Contains("format: pdf", full.Markdown);
        Assert.Contains("pages: 3", full.Markdown);
        Assert.Contains("## Page 1", full.Markdown);
        Assert.Contains("## Page 2", full.Markdown);
        Assert.Contains("## Page 3", full.Markdown);
        Assert.Contains("Page one alpha.", full.Markdown);
        Assert.Contains("Page two beta.", full.Markdown);
        Assert.Contains("Page three gamma.", full.Markdown);
        Assert.True(full.EstimatedRawTokens > full.EstimatedMarkdownTokens);
        Assert.True(full.EstimatedTokenSavingsPercent > 90.0);

        DocumentMarkdownResult slice = DocumentMarkdownConverter.ConvertPdfBytes(
            pdf,
            "sample.pdf",
            new DocumentMarkdownOptions { StartPage = 2, EndPage = 2, IncludeFrontmatter = false });

        Assert.Equal(3, slice.PageCount);
        Assert.Equal(1, slice.IncludedPageCount);
        Assert.DoesNotContain("Page one alpha.", slice.Markdown);
        Assert.Contains("Page two beta.", slice.Markdown);
        Assert.DoesNotContain("Page three gamma.", slice.Markdown);
    }

    [Fact]
    public void ConvertPdfBytes_HeadingSizesBulletsAndTruncation_WorkAsExpected()
    {
        byte[] pdf = BuildMinimalStyledPdf(
            ("Quarterly Architecture Report", 24),
            ("Section Overview", 16),
            ("Body paragraph describing the pipeline.", 11),
            ("Second line of regular body text.", 11),
            ("Third line of regular body text.", 11),
            ("• First bullet item", 11),
            ("• Second bullet item", 11));

        DocumentMarkdownResult md = DocumentMarkdownConverter.ConvertPdfBytes(
            pdf,
            "report.pdf",
            new DocumentMarkdownOptions { IncludeFrontmatter = false });

        Assert.Contains("# Quarterly Architecture Report", md.Markdown);
        Assert.Contains("## Section Overview", md.Markdown);
        Assert.Contains("Body paragraph describing the pipeline.", md.Markdown);
        Assert.Contains("- First bullet item", md.Markdown);
        Assert.Contains("- Second bullet item", md.Markdown);

        DocumentMarkdownResult truncated = DocumentMarkdownConverter.ConvertPdfBytes(
            pdf,
            "report.pdf",
            new DocumentMarkdownOptions { IncludeFrontmatter = false, MaxCharacters = 60 });

        Assert.True(truncated.Truncated);
        Assert.Contains("<!-- truncated:", truncated.Markdown);
    }

    [Fact]
    public void ConvertPdfBytes_RemappedFont_RecoversTextAndStripsHiddenTraps()
    {
        byte[] cour = File.ReadAllBytes(TestFontResolver.RequirePrimaryMonospacePath());
        string clean = "Recovered secret document text.";
        byte[] pdf = TestDocumentFixtureBuilder.BuildRemappedPdf(
            cour,
            clean,
            includeHiddenAndNotice: true);

        DocumentMarkdownResult md = DocumentMarkdownConverter.ConvertPdfBytes(
            pdf,
            "remapped.pdf",
            new DocumentMarkdownOptions
            {
                IncludeFrontmatter = true,
                ExtractionOptions = new DocumentExtractionOptions
                {
                    ReferenceFontBytes = cour,
                    RemoveHiddenText = true,
                },
            });

        Assert.True(md.Extraction?.HasRemappedFonts);
        Assert.Contains("has_remapped_fonts: true", md.Markdown);
        Assert.Contains("Recovered", md.Markdown);
    }

    [Fact]
    public void ConvertHtml_PreservesStructureTablesAndBlocksJavascriptLinks()
    {
        const string html = """
            <!DOCTYPE html>
            <html>
            <body>
              <h1>Glacier Spec</h1>
              <p>Read the <strong>fast</strong> and <em>clean</em> <a href="https://glaciersoftware.dev">docs</a>.</p>
              <p><a href="javascript:alert(1)">unsafe click</a></p>
              <div style="display:none">HIDDEN_TRAP_XYZ</div>
              <ul>
                <li>Alpha</li>
                <li>Beta</li>
              </ul>
              <blockquote>Quoted note.</blockquote>
              <pre><code class="language-csharp">Console.WriteLine(42);</code></pre>
              <table>
                <tr><th>Key</th><th>Value</th></tr>
                <tr><td>AOT</td><td>true</td></tr>
              </table>
            </body>
            </html>
            """;

        DocumentMarkdownResult res = DocumentMarkdownConverter.ConvertHtml(
            html,
            "spec.html",
            new DocumentMarkdownOptions { IncludeFrontmatter = true });

        Assert.Equal("HTML", res.SourceKind);
        Assert.Contains("# Glacier Spec", res.Markdown);
        Assert.Contains("**fast**", res.Markdown);
        Assert.Contains("*clean*", res.Markdown);
        Assert.Contains("[docs](https://glaciersoftware.dev)", res.Markdown);
        Assert.DoesNotContain("javascript:", res.Markdown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HIDDEN_TRAP_XYZ", res.Markdown);
        Assert.Contains("- Alpha", res.Markdown);
        Assert.Contains("- Beta", res.Markdown);
        Assert.Contains("> Quoted note.", res.Markdown);
        Assert.Contains("```csharp", res.Markdown);
        Assert.Contains("Console.WriteLine(42);", res.Markdown);
        Assert.Contains("| Key | Value |", res.Markdown);
        Assert.Contains("| AOT | true |", res.Markdown);
    }

    [Fact]
    public void ConvertFile_CsvTsvJsonAndText_EmitExpectedMarkdown()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"glacier_pdf_md_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string csvPath = Path.Combine(tempDir, "data.csv");
            File.WriteAllText(csvPath, "Name,Role\n\"Cowley, Ian\",Creator\n\"Glacier | PDF\",Tool\n", Encoding.UTF8);
            DocumentMarkdownResult csv = DocumentMarkdownConverter.ConvertFile(csvPath, new DocumentMarkdownOptions { IncludeFrontmatter = false });
            Assert.Equal("CSV", csv.SourceKind);
            Assert.Contains("| Name | Role |", csv.Markdown);
            Assert.Contains("| Cowley, Ian | Creator |", csv.Markdown);
            Assert.Contains("| Glacier \\| PDF | Tool |", csv.Markdown);

            string tsvPath = Path.Combine(tempDir, "data.tsv");
            File.WriteAllText(tsvPath, "Col1\tCol2\n1\t2\n", Encoding.UTF8);
            DocumentMarkdownResult tsv = DocumentMarkdownConverter.ConvertFile(tsvPath, new DocumentMarkdownOptions { IncludeFrontmatter = false });
            Assert.Equal("TSV", tsv.SourceKind);
            Assert.Contains("| Col1 | Col2 |", tsv.Markdown);

            string jsonPath = Path.Combine(tempDir, "meta.json");
            File.WriteAllText(jsonPath, "{\"ok\":true}", Encoding.UTF8);
            DocumentMarkdownResult json = DocumentMarkdownConverter.ConvertFile(jsonPath, new DocumentMarkdownOptions { IncludeFrontmatter = false });
            Assert.Equal("JSON", json.SourceKind);
            Assert.Contains("```json\n{\"ok\":true}\n```", json.Markdown);

            string txtPath = Path.Combine(tempDir, "note.txt");
            File.WriteAllText(txtPath, "Clean\u200B text.\n\n\n\nNext paragraph.", Encoding.UTF8);
            DocumentMarkdownResult txt = DocumentMarkdownConverter.ConvertFile(txtPath, new DocumentMarkdownOptions { IncludeFrontmatter = false });
            Assert.Equal("TEXT", txt.SourceKind);
            Assert.DoesNotContain("\u200B", txt.Markdown, StringComparison.Ordinal);
            Assert.Contains("Clean text.\n\nNext paragraph.", txt.Markdown);

            string badPath = Path.Combine(tempDir, "archive.bin");
            File.WriteAllBytes(badPath, [1, 2, 3]);
            Assert.Throws<NotSupportedException>(() => DocumentMarkdownConverter.ConvertFile(badPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static byte[] BuildMinimalStyledPdf(params (string Text, int Size)[] lines)
    {
        var content = new StringBuilder();
        content.AppendLine("BT");
        int y = 760;
        foreach (var (text, size) in lines)
        {
            string escaped = text
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("(", "\\(", StringComparison.Ordinal)
                .Replace(")", "\\)", StringComparison.Ordinal)
                .Replace("•", "\\225", StringComparison.Ordinal);
            content.AppendLine($"/F1 {size} Tf");
            content.AppendLine($"1 0 0 1 50 {y} Tm");
            content.AppendLine($"({escaped}) Tj");
            y -= size + 8;
        }
        content.AppendLine("ET");

        byte[] streamBytes = Encoding.Latin1.GetBytes(content.ToString());
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /Length {streamBytes.Length} >>\nstream\n{Encoding.Latin1.GetString(streamBytes)}\nendstream",
        ];

        using var ms = new MemoryStream();
        ms.Write("%PDF-1.4\n"u8);
        var offsets = new long[objects.Length + 1];
        for (int i = 0; i < objects.Length; i++)
        {
            offsets[i + 1] = ms.Position;
            ms.Write(Encoding.Latin1.GetBytes($"{i + 1} 0 obj\n{objects[i]}\nendobj\n"));
        }
        long xref = ms.Position;
        ms.Write(Encoding.Latin1.GetBytes($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n"));
        for (int i = 1; i <= objects.Length; i++)
        {
            ms.Write(Encoding.Latin1.GetBytes($"{offsets[i]:D10} 00000 n \n"));
        }
        ms.Write(Encoding.Latin1.GetBytes($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
        return ms.ToArray();
    }
}
