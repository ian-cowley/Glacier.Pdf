namespace Glacier.Pdf.Recognition;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Glacier.Graphics;
using Glacier.Graphics.Text;
using Glacier.Graphics.Vector;
using Glacier.Pdf.Fonts;
using Glacier.Tensor.Core;

/// <summary>
/// Options controlling which reference fonts are included in a <see cref="ReferenceFontBank"/>.
/// </summary>
public sealed class ReferenceBankOptions
{
    public IReadOnlyCollection<string>? ExcludeFamilies { get; init; }
    public byte[]? ExactReferenceFontBytes { get; init; }
}

/// <summary>
/// Holds pre-extracted visual <see cref="GlyphSignature"/> templates across multiple local TrueType reference fonts,
/// packed into Structure-of-Arrays (SoA) buffers and 64-byte aligned <see cref="Tensor{T}"/> matrices
/// for batched AVX-512 GEMM scoring.
/// </summary>
public sealed unsafe class ReferenceFontBank : IDisposable
{
    private static readonly Lazy<ReferenceFontBank> SharedDefault = new(() => Create());

    public static ReferenceFontBank Default => SharedDefault.Value;

    private static readonly (string Family, string[] FileCandidates)[] DefaultSystemFonts =
    [
        ("Courier New", [@"C:\Windows\Fonts\cour.ttf", "/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf", "/System/Library/Fonts/Courier.ttc"]),
        ("Lucida Sans Typewriter", [@"C:\Windows\Fonts\LTYPE.TTF"]),
        ("Consolas", [@"C:\Windows\Fonts\consola.ttf"]),
        ("Cascadia Mono", [@"C:\Windows\Fonts\CascadiaMono.ttf"]),
        ("Lucida Console", [@"C:\Windows\Fonts\lucon.ttf"]),
        ("Times New Roman", [@"C:\Windows\Fonts\times.ttf", "/usr/share/fonts/truetype/liberation/LiberationSerif-Regular.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSerif.ttf"]),
        ("Georgia", [@"C:\Windows\Fonts\georgia.ttf"]),
        ("Arial", [@"C:\Windows\Fonts\arial.ttf", "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"]),
        ("Segoe UI", [@"C:\Windows\Fonts\segoeui.ttf"]),
    ];

    public static readonly IReadOnlyList<string> ReferenceCharacters = BuildCharacterSet();
    public static readonly HashSet<string> KnownCharacterSet = new(ReferenceCharacters, StringComparer.Ordinal);

    public IReadOnlyList<GlyphSignature> Templates { get; }
    public IReadOnlyList<GlyphSignature> ExactTemplates { get; }
    public IReadOnlyList<string> LoadedFamilies { get; }

    internal Tensor<float> BlurredMatrix { get; }
    internal Tensor<float> HogMatrix { get; }
    internal Tensor<float> ProjMatrix { get; }

    internal readonly GlyphSignature[] TemplateArray;
    internal readonly float[] TmplRelTop;
    internal readonly float[] TmplRelBottom;
    internal readonly float[] TmplRelHeight;
    internal readonly float[] TmplRelWidth;
    internal readonly int[] TmplHoles;
    internal readonly int[] TmplComps;
    internal readonly byte[] TmplMono;
    internal readonly byte[] TmplAscii;
    internal readonly string[] TmplChars;
    internal readonly string[] TmplFonts;

    private ReferenceFontBank(
        List<GlyphSignature> templates,
        List<GlyphSignature> exactTemplates,
        List<string> loadedFamilies)
    {
        Templates = templates;
        ExactTemplates = exactTemplates;
        LoadedFamilies = loadedFamilies;

        int tCount = templates.Count;
        TemplateArray = [.. templates];
        TmplRelTop = new float[tCount];
        TmplRelBottom = new float[tCount];
        TmplRelHeight = new float[tCount];
        TmplRelWidth = new float[tCount];
        TmplHoles = new int[tCount];
        TmplComps = new int[tCount];
        TmplMono = new byte[tCount];
        TmplAscii = new byte[tCount];
        TmplChars = new string[tCount];
        TmplFonts = new string[tCount];

        const int gridLen = GlyphSignature.GridSize * GlyphSignature.GridSize;
        const int hogLen = 128;
        const int projLen = GlyphSignature.GridSize * 2;

        BlurredMatrix = new Tensor<float>(Math.Max(1, tCount), gridLen);
        HogMatrix = new Tensor<float>(Math.Max(1, tCount), hogLen);
        ProjMatrix = new Tensor<float>(Math.Max(1, tCount), projLen);

        float* pBlur = BlurredMatrix.DataPointer;
        float* pHog = HogMatrix.DataPointer;
        float* pProj = ProjMatrix.DataPointer;

        for (int i = 0; i < tCount; i++)
        {
            GlyphSignature g = TemplateArray[i];
            TmplRelTop[i] = g.RelTop;
            TmplRelBottom[i] = g.RelBottom;
            TmplRelHeight[i] = g.RelHeight;
            TmplRelWidth[i] = g.RelWidth;
            TmplHoles[i] = g.HoleCount;
            TmplComps[i] = g.ComponentCount;
            TmplMono[i] = g.SourceIsMonospaced ? (byte)1 : (byte)0;
            TmplAscii[i] = g.Character.Length == 1 && g.Character[0] is >= ' ' and <= '~' ? (byte)1 : (byte)0;
            TmplChars[i] = g.Character;
            TmplFonts[i] = g.SourceFontFamily;

            g.BlurredNorm48.AsSpan().CopyTo(new Span<float>(pBlur + (long)i * gridLen, gridLen));
            g.Hog128.AsSpan().CopyTo(new Span<float>(pHog + (long)i * hogLen, hogLen));

            float* dstProj = pProj + (long)i * projLen;
            for (int k = 0; k < 48; k++)
            {
                dstProj[k] = g.ProjX48[k] * 0.5f;
                dstProj[48 + k] = g.ProjY48[k] * 0.5f;
            }
        }
    }

    public static ReferenceFontBank Create(ReferenceBankOptions? options = null)
    {
        var templates = new List<GlyphSignature>(2048);
        var exactTemplates = new List<GlyphSignature>(256);
        var loadedFamilies = new List<string>();
        var excluded = new HashSet<string>(
            options?.ExcludeFamilies ?? [],
            StringComparer.OrdinalIgnoreCase);

        if (options?.ExactReferenceFontBytes is { Length: > 0 } exactBytes)
        {
            byte[] sfnt = WoffDecoder.NormalizeToSfnt(exactBytes);
            var ttf = new TrueTypeFont(sfnt);
            if (ttf.HasGlyfTable)
            {
                ParsedFont? parsed = TryParseSfnt(sfnt);
                string label = string.IsNullOrWhiteSpace(parsed?.FamilyName) ? "Reference" : parsed.FamilyName;
                ExtractFontTemplates(ttf, parsed, $"{label} (ref)", exactTemplates, extractPathSamples: true);
                templates.AddRange(exactTemplates);
                loadedFamilies.Add($"{label} (ref)");
            }
        }

        var resolved = new List<(string Family, string Path)>(DefaultSystemFonts.Length);
        foreach (var (family, candidates) in DefaultSystemFonts)
        {
            if (excluded.Contains(family)) continue;
            string? path = candidates.FirstOrDefault(File.Exists);
            if (path is not null)
            {
                resolved.Add((family, path));
            }
        }

        var perFamilyResults = new List<GlyphSignature>[resolved.Count];
        Parallel.For(0, resolved.Count, idx =>
        {
            var (family, path) = resolved[idx];
            var localList = new List<GlyphSignature>(220);
            try
            {
                byte[] fontBytes = File.ReadAllBytes(path);
                var ttf = new TrueTypeFont(fontBytes);
                if (ttf.HasGlyfTable)
                {
                    ExtractFontTemplates(ttf, parsed: null, family, localList, extractPathSamples: false);
                }
            }
            catch
            {
                // Skip unreadable or non-TTF system fonts gracefully
            }
            perFamilyResults[idx] = localList;
        });

        for (int idx = 0; idx < resolved.Count; idx++)
        {
            if (perFamilyResults[idx].Count > 0)
            {
                templates.AddRange(perFamilyResults[idx]);
                loadedFamilies.Add(resolved[idx].Family);
            }
        }

        return new ReferenceFontBank(templates, exactTemplates, loadedFamilies);
    }

    private static void ExtractFontTemplates(
        TrueTypeFont ttf,
        ParsedFont? parsed,
        string label,
        List<GlyphSignature> target,
        bool extractPathSamples)
    {
        var glyphMap = new List<(string ch, ushort gid)>(ReferenceCharacters.Count);
        foreach (string ch in ReferenceCharacters)
        {
            if (ch == " ") continue;

            int cp = char.ConvertToUtf32(ch, 0);
            int gid = ttf.GetGlyphIndex(cp);
            if (gid <= 0) continue;
            glyphMap.Add((ch, (ushort)gid));
        }

        if (glyphMap.Count == 0) return;

        FontMetricCalibration calibration = GlyphFeatureExtractor.CalibrateFont(
            ttf,
            parsed,
            glyphMap.Select(static p => p.gid));

        if (parsed is null || parsed.CapHeight <= 0)
        {
            float emScale = 100f / Math.Max(1, (int)ttf.UnitsPerEm);
            var capSamples = new List<float>(6);
            foreach (char c in new[] { 'H', 'E', 'M', 'T', 'Z', 'I' })
            {
                int g = ttf.GetGlyphIndex(c);
                if (g <= 0) continue;
                VectorPath p = ttf.GetGlyphPath(g);
                if (p.PointCount < 3) continue;
                RectF b = p.ComputeBounds();
                float h = b.Bottom * emScale;
                if (h > 20f) capSamples.Add(h);
            }

            if (capSamples.Count >= 3)
            {
                capSamples.Sort();
                float exactCap = capSamples[capSamples.Count / 2];
                calibration = calibration with { CapHeight = exactCap };
            }
        }

        foreach (var (ch, gid) in glyphMap)
        {
            GlyphSignature sig = GlyphFeatureExtractor.Extract(
                ttf, gid, calibration, ch, label, extractPathSamples);
            if (!sig.IsBlank)
            {
                target.Add(sig);
            }
        }
    }

    private static ParsedFont? TryParseSfnt(byte[] sfnt)
    {
        try
        {
            return SfntFontParser.Parse(sfnt);
        }
        catch
        {
            return null;
        }
    }

    private static List<string> BuildCharacterSet()
    {
        var chars = new List<string>();
        for (int cp = 0x20; cp <= 0x7E; cp++)
        {
            chars.Add(char.ConvertFromUtf32(cp));
        }

        const string extra =
            "“”‘’—–…•·©®™£€§°×÷«»¡¿" +
            "ÁÀÂÄÃÅÆÇÉÈÊËÍÌÎÏÑÓÒÔÖØŒÚÙÛÜÝŸ" +
            "áàâäãåæçéèêëíìîïñóòôöøœúùûüýÿß" +
            "ŋŊṟṞṯṮṉṈḻḺḏḎāēīōūĀĒĪŌŪ";

        foreach (var rune in extra.EnumerateRunes())
        {
            string s = rune.ToString();
            if (!chars.Contains(s))
            {
                chars.Add(s);
            }
        }

        return chars;
    }

    public void Dispose()
    {
        BlurredMatrix.Dispose();
        HogMatrix.Dispose();
        ProjMatrix.Dispose();
    }
}
