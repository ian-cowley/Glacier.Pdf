namespace Glacier.Pdf.Tests;

using System.IO;
using Glacier.Pdf.Documents;
using Glacier.Pdf.Tests.Fixtures;
using Glacier.Scrape.Sanitization;
using Xunit;

public class PdfTextExtractorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExtractBytes_RemappedPdf_WithCorruptToUnicodeAndTr3Text_RecoversCleanText(bool compressContent)
    {
        string courPath = TestFontResolver.RequirePrimaryMonospacePath();
        byte[] cour = File.ReadAllBytes(courPath);
        string cleanText =
            "SCENE 1 - MELBOURNE\n" +
            "The screenplay remains legible to human eyes.\f" +
            "SCENE 2 - PAGE TWO\n" +
            "Year 2026 marks 100% recovery of line 10.";

        byte[] pdf = TestDocumentFixtureBuilder.BuildRemappedPdf(
            cour,
            cleanText,
            TestPostTableMode.Strip,
            compressContentStream: compressContent,
            includeHiddenAndNotice: true,
            seed: 4242);

        DocumentExtractionResult result = PdfTextExtractor.ExtractBytes(pdf);

        Assert.Equal("PDF", result.SourceKind);
        Assert.True(result.HasRemappedFonts);
        Assert.Contains(result.Findings, static f => f.Category == SanitizationCategory.InvisiblePdfText && f.Removed);
        Assert.DoesNotContain("has not given permission", result.ExtractedText);

        Assert.Contains("SCENE 1 - MELBOURNE", result.ExtractedText);
        Assert.Contains("The screenplay remains legible to human eyes.", result.ExtractedText);
        Assert.Contains("SCENE 2 - PAGE TWO", result.ExtractedText);
        Assert.Contains("Year 2026 marks 100% recovery of line 10.", result.ExtractedText);
    }

    [Fact]
    public void ExtractBytes_NormalUnremappedPdf_PassesThroughCleanly()
    {
        string courPath = TestFontResolver.RequirePrimaryMonospacePath();
        byte[] cour = File.ReadAllBytes(courPath);
        string cleanText = "This is a completely normal PDF document.\nLine two works out of the box.";

        byte[] pdf = TestDocumentFixtureBuilder.BuildNormalPdf(cour, cleanText, compressContentStream: true);
        DocumentExtractionResult result = PdfTextExtractor.ExtractBytes(pdf);

        string fontDiag = string.Join("; ", result.Fonts.Select(static f =>
            $"{f.Name}/{f.FamilyName}: remapped={f.HasRemappedCmap}, mono={f.IsMonospaced}, mapped={f.MappedGlyphCount}, cls={f.ClassifiedGlyphCount}, pua={f.PuaGlyphRatio:0.###}, mismatch={f.VisualMismatchRatio:0.###}, badPost={f.InconsistentPostNameCount}, conf={f.MeanConfidence:0.###}"));
        Assert.False(result.HasRemappedFonts, $"Unexpected remapped flag on '{courPath}': {fontDiag}");
        Assert.False(result.PolicyNoticeDetected);
        Assert.Equal(cleanText, result.ExtractedText);
    }
}
