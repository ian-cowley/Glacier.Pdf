namespace Glacier.Pdf.Documents;

using System.Collections.Generic;
using System.Linq;
using Glacier.Pdf.Recognition;
using Glacier.Scrape.Sanitization;

/// <summary>
/// Options controlling how PDF, HTML, and font documents are parsed, sanitized, and visually recovered.
/// </summary>
public sealed class DocumentExtractionOptions
{
    /// <summary>Optional unscrambled reference font bytes for exact outline calibration.</summary>
    public byte[]? ReferenceFontBytes { get; init; }

    /// <summary>Optional custom <see cref="ReferenceFontBank"/> (for holdout evaluation or shared bank reuse).</summary>
    public ReferenceFontBank? ReferenceBank { get; init; }

    /// <summary>Forces visual glyph recovery across all embedded fonts regardless of <c>cmap</c>/<c>ToUnicode</c> status.</summary>
    public bool ForceVisualRecovery { get; init; }

    /// <summary>Removes hidden or zero-opacity PDF/HTML text traps during extraction. Default is <see langword="true"/>.</summary>
    public bool RemoveHiddenText { get; init; } = true;

    /// <summary>
    /// Preserves detected AI training or copyright policy notices in extracted text while recording structured findings.
    /// Default is <see langword="true"/>.
    /// </summary>
    public bool PreservePolicyNotices { get; init; } = true;

    /// <summary>Base directory used to resolve relative font or stylesheet URIs in HTML documents.</summary>
    public string? BaseDirectory { get; init; }

    internal ReferenceFontBank ResolveBank()
    {
        if (ReferenceBank is not null) return ReferenceBank;
        if (ReferenceFontBytes is { Length: > 0 })
        {
            return ReferenceFontBank.Create(new ReferenceBankOptions
            {
                ExactReferenceFontBytes = ReferenceFontBytes,
            });
        }
        return ReferenceFontBank.Default;
    }
}

/// <summary>
/// Integrity and visual classification diagnostics for a single embedded or inspected font.
/// </summary>
public sealed record FontIntegrityReport(
    string Name,
    string FamilyName,
    bool HasRemappedCmap,
    bool IsMonospaced,
    int MappedGlyphCount,
    int ClassifiedGlyphCount,
    double PuaGlyphRatio,
    double VisualMismatchRatio,
    int InconsistentPostNameCount,
    double MeanConfidence);

/// <summary>
/// Complete extraction, font integrity, and sanitization output returned by <c>Glacier.Pdf</c>.
/// </summary>
public sealed class DocumentExtractionResult
{
    public required string ExtractedText { get; init; }
    public string? SanitizedHtml { get; init; }
    public required string SourceKind { get; init; }
    public bool HasRemappedFonts => Fonts.Any(static f => f.HasRemappedCmap);
    public bool PolicyNoticeDetected { get; init; }
    public List<FontIntegrityReport> Fonts { get; } = [];
    public List<SanitizationFinding> Findings { get; } = [];
    public List<string> Warnings { get; } = [];
}

internal static class DocumentExtractionResultExtensions
{
    public static DocumentExtractionResult WithCopiedDiagnosticsFrom(
        this DocumentExtractionResult target,
        DocumentExtractionResult source)
    {
        target.Fonts.AddRange(source.Fonts);
        target.Findings.AddRange(source.Findings);
        target.Warnings.AddRange(source.Warnings);
        return target;
    }
}
