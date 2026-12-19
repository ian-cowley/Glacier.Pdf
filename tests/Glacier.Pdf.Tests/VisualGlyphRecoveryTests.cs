namespace Glacier.Pdf.Tests;

using System;
using System.IO;
using System.Text;
using Glacier.Graphics;
using Glacier.Graphics.Codecs.Png;
using Glacier.Graphics.Raster;
using Glacier.Pdf.Documents;
using Glacier.Pdf.Fonts;
using Glacier.Pdf.Recognition;
using Glacier.Pdf.Tests.Fixtures;
using Xunit;

public class VisualGlyphRecoveryTests
{
    private const string ScreenplaySample =
        "INT. MELBOURNE WRITERS' ROOM - DAY\n" +
        "RMIT University published typography benchmarks in December 2026 with 395 Courier-spaced glyphs. " +
        "I told 10 authors that O and 0 or l and I must still recover cleanly: \"Check line 101!\"";

    [Fact]
    public void ExactReferenceFont_Recovers100Percent_IncludingSupportedUnicodeGlyphs()
    {
        string courPath = TestFontResolver.RequirePrimaryMonospacePath();
        byte[] cour = File.ReadAllBytes(courPath);
        ParsedFont parsed = SfntFontParser.Parse(cour);

        var candidateText = new StringBuilder(
            "The quick brown fox jumps over the lazy dog! 0123456789 .,;:'\"-()[]/? ");
        foreach (string extra in new[] { "ä", "é", "ö", "ü", "ŋ", "Ŋ", "ā", "ē", "ī", "ō", "ū" })
        {
            int cp = char.ConvertToUtf32(extra, 0);
            if (parsed.CodePointToGlyphId.ContainsKey(cp))
            {
                candidateText.Append(extra);
            }
        }

        string sample = candidateText.ToString();
        var (remappedTtf, _, remappedText) = TestDocumentFixtureBuilder.BuildRemappedFont(
            cour, sample, TestPostTableMode.Strip, seed: 777);

        DocumentExtractionResult result = FontGlyphAnalyzer.RecoverText(
            remappedTtf,
            remappedText,
            new DocumentExtractionOptions { ReferenceFontBytes = cour });

        Assert.True(result.HasRemappedFonts);
        Assert.Equal(sample.Trim(), result.ExtractedText);
    }

    [Fact]
    public void HoldoutUnseenFont_CourierNewExcluded_StrippedPost_RecoversAccurately()
    {
        var primary = TestFontResolver.FindPrimaryMonospace();
        Assert.NotNull(primary);
        byte[] cour = File.ReadAllBytes(primary.Value.Path);
        ReferenceFontBank holdoutBank = ReferenceFontBank.Create(new ReferenceBankOptions
        {
            ExcludeFamilies = [primary.Value.FamilyName],
        });

        Assert.DoesNotContain(holdoutBank.LoadedFamilies, f => f.Equals(primary.Value.FamilyName, StringComparison.OrdinalIgnoreCase));

        var (remappedTtf, _, remappedText) = TestDocumentFixtureBuilder.BuildRemappedFont(
            cour, ScreenplaySample, TestPostTableMode.Strip, seed: 2026);

        DocumentExtractionResult result = FontGlyphAnalyzer.RecoverText(
            remappedTtf,
            remappedText,
            new DocumentExtractionOptions { ReferenceBank = holdoutBank });

        Assert.True(result.HasRemappedFonts);
        double accuracy = ComputeCharAccuracy(ScreenplaySample, result.ExtractedText);
        Assert.True(accuracy >= 0.98, $"Expected >=98% holdout accuracy on Courier New, got {accuracy:P2}.\nActual:\n{result.ExtractedText}");
    }

    [Fact]
    public void HoldoutUnseenFont_CourierNewExcluded_InconsistentPostNames_DetectedAndRejected()
    {
        var primary = TestFontResolver.FindPrimaryMonospace();
        Assert.NotNull(primary);
        byte[] cour = File.ReadAllBytes(primary.Value.Path);
        ReferenceFontBank holdoutBank = ReferenceFontBank.Create(new ReferenceBankOptions
        {
            ExcludeFamilies = [primary.Value.FamilyName],
        });

        var (remappedTtf, _, remappedText) = TestDocumentFixtureBuilder.BuildRemappedFont(
            cour, ScreenplaySample, TestPostTableMode.Inconsistent, seed: 9001);

        DocumentExtractionResult result = FontGlyphAnalyzer.RecoverText(
            remappedTtf,
            remappedText,
            new DocumentExtractionOptions { ReferenceBank = holdoutBank });

        Assert.True(result.HasRemappedFonts);
        Assert.True(result.Fonts[0].InconsistentPostNameCount > 5,
            $"Expected inconsistent post names to be detected, got {result.Fonts[0].InconsistentPostNameCount}");

        double accuracy = ComputeCharAccuracy(ScreenplaySample, result.ExtractedText);
        Assert.True(accuracy >= 0.98, $"Expected >=98% accuracy despite inconsistent post names, got {accuracy:P2}.\nActual:\n{result.ExtractedText}");
    }

    [Fact]
    public void HoldoutUnseenFont_ConsolasExcluded_RecoversAccurately()
    {
        var secondary = TestFontResolver.FindSecondaryMonospace();
        Assert.NotNull(secondary);
        byte[] consola = File.ReadAllBytes(secondary.Value.Path);
        ReferenceFontBank holdoutBank = ReferenceFontBank.Create(new ReferenceBankOptions
        {
            ExcludeFamilies = [secondary.Value.FamilyName],
        });

        Assert.DoesNotContain(holdoutBank.LoadedFamilies, f => f.Equals(secondary.Value.FamilyName, StringComparison.OrdinalIgnoreCase));

        var (remappedTtf, _, remappedText) = TestDocumentFixtureBuilder.BuildRemappedFont(
            consola, ScreenplaySample, TestPostTableMode.Strip, seed: 555);

        DocumentExtractionResult result = FontGlyphAnalyzer.RecoverText(
            remappedTtf,
            remappedText,
            new DocumentExtractionOptions { ReferenceBank = holdoutBank });

        Assert.True(result.HasRemappedFonts);
        double accuracy = ComputeCharAccuracy(ScreenplaySample, result.ExtractedText);
        Assert.True(accuracy >= 0.97, $"Expected >=97% holdout accuracy on Consolas, got {accuracy:P2}.\nActual:\n{result.ExtractedText}");
    }

    [Fact]
    public void GlyphSheetRenderer_ProducesValidGlacierDecodablePng()
    {
        var primary = TestFontResolver.FindPrimaryMonospace();
        Assert.NotNull(primary);
        byte[] cour = File.ReadAllBytes(primary.Value.Path);
        ReferenceFontBank holdoutBank = ReferenceFontBank.Create(new ReferenceBankOptions
        {
            ExcludeFamilies = [primary.Value.FamilyName],
        });

        var (remappedTtf, _, _) = TestDocumentFixtureBuilder.BuildRemappedFont(
            cour, ScreenplaySample, TestPostTableMode.Inconsistent, seed: 4242);

        (FontClassificationResult cls, _) = FontGlyphAnalyzer.InspectFont(
            remappedTtf,
            new DocumentExtractionOptions { ReferenceBank = holdoutBank });

        byte[] pngBytes = GlyphSheetRenderer.RenderContactSheetPng(remappedTtf, cls);

        Assert.True(pngBytes.Length > 1024);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], pngBytes[..8]);

        using LinearFramebuffer decoded = PngDecoder.Decode(pngBytes);
        int expectedRows = Math.Max(1, (cls.Predictions.Count + 7) / 8);
        Assert.Equal(1024, decoded.Width);
        Assert.Equal(44 + expectedRows * 110, decoded.Height);

        Assert.Equal(new Rgba32(248, 250, 252, 255), decoded.GetPixel(0, 0));
        Assert.Equal(new Rgba32(203, 213, 225, 255), decoded.GetPixel(2, 46));

        int inkPixels = 0;
        Span<Rgba32> pixels = decoded.AsRgbaSpan();
        var bg = new Rgba32(248, 250, 252, 255);
        var border = new Rgba32(203, 213, 225, 255);
        for (int i = 0; i < pixels.Length; i++)
        {
            Rgba32 px = pixels[i];
            if (px != bg && px != border)
            {
                inkPixels++;
            }
        }

        Assert.True(inkPixels > 2000, $"Expected rendered glyph/text ink pixels > 2000, got {inkPixels}.");
    }

    private static double ComputeCharAccuracy(string expected, string actual)
    {
        string e = expected.Replace("\r\n", "\n").Trim();
        string a = actual.Replace("\r\n", "\n").Trim();
        int len = Math.Max(e.Length, a.Length);
        if (len == 0) return 1.0;

        int minLen = Math.Min(e.Length, a.Length);
        int matches = 0;
        for (int i = 0; i < minLen; i++)
        {
            if (e[i] == a[i]) matches++;
        }
        return (double)matches / len;
    }
}
