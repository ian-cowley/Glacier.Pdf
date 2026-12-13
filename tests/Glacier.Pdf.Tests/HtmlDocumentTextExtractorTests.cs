namespace Glacier.Pdf.Tests;

using System;
using System.IO;
using Glacier.Pdf.Documents;
using Glacier.Pdf.Tests.Fixtures;
using Glacier.Scrape.Sanitization;
using Xunit;

public class HtmlDocumentTextExtractorTests
{
    private const string CourierPath = @"C:\Windows\Fonts\cour.ttf";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExtractHtml_DefaultOptions_SanitizesHiddenElements_AndPreservesPolicyNotice(bool useWoff1)
    {
        if (!File.Exists(CourierPath)) return;

        byte[] cour = File.ReadAllBytes(CourierPath);
        string cleanText =
            "Melbourne writers published a short story in 2026.\n" +
            "Every line break and quote \"remains intact\" after decoding.";

        string html = TestDocumentFixtureBuilder.BuildRemappedHtml(
            cour,
            cleanText,
            useWoff1: useWoff1,
            postMode: TestPostTableMode.Strip,
            includeHiddenAndNotice: true,
            seed: 8080);

        DocumentExtractionResult result = HtmlDocumentTextExtractor.ExtractHtml(html);

        Assert.Equal("HTML", result.SourceKind);
        Assert.True(result.HasRemappedFonts);
        Assert.True(result.PolicyNoticeDetected);
        Assert.Contains(result.Findings, static f => f.Category == SanitizationCategory.HiddenDomElement && f.Removed);
        Assert.Contains(result.Findings, static f => f.Category == SanitizationCategory.ClipboardHijackScript && f.Removed);
        Assert.Contains(result.Findings, static f => f.Category == SanitizationCategory.StealthUnicode && f.Removed);
        Assert.Contains(result.Findings, static f => f.Category == SanitizationCategory.PolicyNotice && !f.Removed);

        Assert.DoesNotContain("Hidden payload XYZ123", result.ExtractedText);
        Assert.Contains("has not given permission", result.ExtractedText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Melbourne writers published a short story in 2026.", result.ExtractedText);
        Assert.Contains("Every line break and quote \"remains intact\" after decoding.", result.ExtractedText);

        Assert.NotNull(result.SanitizedHtml);
        Assert.DoesNotContain("<script", result.SanitizedHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("oncopy", result.SanitizedHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("replaced remapped @font-face", result.SanitizedHtml);
    }

    [Fact]
    public void ExtractHtml_WhenPreservePolicyNoticesIsFalse_OmitsDetectedNotice()
    {
        if (!File.Exists(CourierPath)) return;

        byte[] cour = File.ReadAllBytes(CourierPath);
        string cleanText = "Short article body sentence.\nSecond paragraph sentence.";

        string html = TestDocumentFixtureBuilder.BuildRemappedHtml(
            cour,
            cleanText,
            useWoff1: true,
            postMode: TestPostTableMode.Strip,
            includeHiddenAndNotice: true,
            seed: 8081);

        DocumentExtractionResult result = HtmlDocumentTextExtractor.ExtractHtml(
            html,
            new DocumentExtractionOptions { PreservePolicyNotices = false });

        Assert.True(result.PolicyNoticeDetected);
        Assert.Contains(result.Findings, static f => f.Category == SanitizationCategory.PolicyNotice && f.Removed);
        Assert.DoesNotContain("has not given permission", result.ExtractedText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Short article body sentence.", result.ExtractedText);
        Assert.Contains("Second paragraph sentence.", result.ExtractedText);
    }
}
