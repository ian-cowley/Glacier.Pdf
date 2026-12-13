namespace Glacier.Pdf.Tests;

using System.IO;
using System.Linq;
using Glacier.Graphics.Text;
using Glacier.Pdf.Fonts;
using Glacier.Pdf.Tests.Fixtures;
using Xunit;

public class SfntFontParserTests
{
    private const string CourierPath = @"C:\Windows\Fonts\cour.ttf";

    [Fact]
    public void Parse_SystemFont_ReadsCmapPostAndMetrics()
    {
        if (!File.Exists(CourierPath)) return;

        byte[] ttf = File.ReadAllBytes(CourierPath);
        ParsedFont parsed = SfntFontParser.Parse(ttf);

        Assert.False(string.IsNullOrWhiteSpace(parsed.FamilyName));
        Assert.True(parsed.UnitsPerEm > 0);
        Assert.True(parsed.NumGlyphs > 100);
        Assert.True(parsed.CodePointToGlyphId.TryGetValue('A', out ushort gidA));
        Assert.NotEqual(0, gidA);
        Assert.True(parsed.GetAdvanceWidth(gidA) > 0);

        var map = TestFontFixtureGenerator.CreateDeterministicRemap(parsed, "AB".Select(static c => (int)c), seed: 1);
        byte[] withPostV2 = TestFontFixtureGenerator.RemapFont(ttf, map, TestPostTableMode.Inconsistent);
        ParsedFont parsedV2 = SfntFontParser.Parse(withPostV2);
        Assert.True(parsedV2.GlyphNames.ContainsKey(gidA));
    }

    [Fact]
    public void RemappedFont_LoadsInGlacierTrueTypeFont()
    {
        if (!File.Exists(CourierPath)) return;

        byte[] ttf = File.ReadAllBytes(CourierPath);
        ParsedFont orig = SfntFontParser.Parse(ttf);
        var map = TestFontFixtureGenerator.CreateDeterministicRemap(orig, "Hello World!".Select(static c => (int)c), seed: 42);

        byte[] remapped = TestFontFixtureGenerator.RemapFont(ttf, map, TestPostTableMode.Strip, "TestRemapped");
        ParsedFont parsedRemapped = SfntFontParser.Parse(remapped);

        Assert.Equal("TestRemapped", parsedRemapped.FamilyName);
        Assert.False(parsedRemapped.CodePointToGlyphId.ContainsKey('H'));
        Assert.True(parsedRemapped.CodePointToGlyphId.ContainsKey(map['H']));
        Assert.Equal(orig.CodePointToGlyphId['H'], parsedRemapped.CodePointToGlyphId[map['H']]);

        var ttfFont = new TrueTypeFont(remapped);
        Assert.True(ttfFont.HasGlyfTable);
        Assert.Equal(orig.CodePointToGlyphId['H'], ttfFont.GetGlyphIndex(map['H']));
    }
}
