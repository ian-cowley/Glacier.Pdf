namespace Glacier.Pdf.Documents;

using System.Collections.Generic;
using System.Linq;
using System.Text;
using Glacier.Pdf.Recognition;
using Glacier.Scrape.Sanitization;

/// <summary>
/// Recovers text paired with a standalone font (<c>.ttf</c>, <c>.otf</c>, <c>.woff</c>, <c>.woff2</c>)
/// and inspects font glyph mappings and <c>cmap</c>/<c>post</c> integrity.
/// </summary>
public static class FontGlyphAnalyzer
{
    public static DocumentExtractionResult RecoverText(
        byte[] fontBytes,
        string encodedText,
        DocumentExtractionOptions? options = null)
    {
        options ??= new DocumentExtractionOptions();
        var (bank, ownsBank) = options.ResolveBank();
        FontClassificationResult cls;
        try
        {
            cls = GlyphClassifier.ClassifyFont(fontBytes, bank);
        }
        finally
        {
            if (ownsBank) bank.Dispose();
        }

        var tokens = new List<DocumentGlyphToken>();
        foreach (Rune rune in encodedText.EnumerateRunes())
        {
            if (TextSanitizer.IsStealthControlChar(rune.Value)) continue;

            if (cls.ParsedFont.CodePointToGlyphId.TryGetValue(rune.Value, out ushort gid))
            {
                tokens.Add(new DocumentGlyphToken(gid, string.Empty));
            }
            else
            {
                tokens.Add(new DocumentGlyphToken(null, rune.ToString()));
            }
        }

        if (cls.HasRemappedCmap || options.ForceVisualRecovery)
        {
            ContextualGlyphRefiner.Refine(tokens, cls.Predictions);
        }

        var sb = new StringBuilder(encodedText.Length);
        foreach (DocumentGlyphToken tok in tokens)
        {
            if (tok.GlyphId is ushort gid && (cls.HasRemappedCmap || options.ForceVisualRecovery))
            {
                string decoded = cls.GetResolvedText(gid);
                sb.Append(string.IsNullOrEmpty(decoded) ? "?" : decoded);
            }
            else if (tok.GlyphId is ushort rawGid && cls.ParsedFont.GetPrimaryCodePoint(rawGid) is int cp)
            {
                sb.Append(char.ConvertFromUtf32(cp));
            }
            else
            {
                sb.Append(tok.LiteralText);
            }
        }

        TextSanitizationResult sanitized = TextSanitizer.Sanitize(
            sb.ToString(),
            new TextSanitizationOptions
            {
                RemoveStealthUnicode = true,
                DetectPolicyNotices = true,
                PreservePolicyNotices = options.PreservePolicyNotices,
            });

        var result = new DocumentExtractionResult
        {
            ExtractedText = sanitized.SanitizedText,
            SourceKind = "Font+Text",
            PolicyNoticeDetected = sanitized.PolicyNoticeDetected,
        };
        result.Fonts.Add(ToReport(cls));
        result.Findings.AddRange(sanitized.Findings);
        return result;
    }

    public static (FontClassificationResult Classification, FontIntegrityReport Report) InspectFont(
        byte[] fontBytes,
        DocumentExtractionOptions? options = null)
    {
        options ??= new DocumentExtractionOptions();
        var (bank, ownsBank) = options.ResolveBank();
        FontClassificationResult cls;
        try
        {
            cls = GlyphClassifier.ClassifyFont(fontBytes, bank);
        }
        finally
        {
            if (ownsBank) bank.Dispose();
        }
        return (cls, ToReport(cls));
    }

    internal static FontIntegrityReport ToReport(FontClassificationResult cls)
    {
        int nonBlank = cls.Predictions.Values.Count(static p => !p.IsBlank);
        double meanConf = nonBlank > 0
            ? cls.Predictions.Values.Where(static p => !p.IsBlank).Average(static p => p.Confidence)
            : 1.0;

        return new FontIntegrityReport(
            cls.ParsedFont.FamilyName,
            cls.ParsedFont.FamilyName,
            cls.HasRemappedCmap,
            cls.Calibration.IsMonospaced,
            cls.ParsedFont.CodePointToGlyphId.Count,
            cls.Predictions.Count,
            cls.PuaRatio,
            cls.MismatchRatio,
            cls.InconsistentPostNameCount,
            meanConf);
    }
}
