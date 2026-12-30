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

    /// <summary>Base directory used to resolve relative font or stylesheet URIs in HTML documents when <see cref="AllowLocalFileResolution"/> is enabled.</summary>
    public string? BaseDirectory { get; init; }

    /// <summary>
    /// Enables resolving relative stylesheet and <c>@font-face</c> URIs inside <see cref="BaseDirectory"/>.
    /// Defaults to <see langword="false"/> to prevent local file disclosure from untrusted HTML.
    /// </summary>
    public bool AllowLocalFileResolution { get; init; }

    internal (ReferenceFontBank Bank, bool OwnsBank) ResolveBank()
    {
        if (ReferenceBank is not null) return (ReferenceBank, false);
        if (ReferenceFontBytes is { Length: > 0 })
        {
            return (ReferenceFontBank.Create(new ReferenceBankOptions
            {
                ExactReferenceFontBytes = ReferenceFontBytes,
            }), true);
        }
        return (ReferenceFontBank.Default, false);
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
/// A single visible text line extracted from a PDF page alongside dominant typography metadata.
/// </summary>
public sealed record ExtractedTextLine(
    string Text,
    double FontSize,
    bool IsBold,
    bool IsMonospace);

/// <summary>
/// Extracted text and typography lines for a single 1-based PDF page.
/// </summary>
public sealed record ExtractedDocumentPage(
    int PageNumber,
    string Text,
    IReadOnlyList<ExtractedTextLine> Lines)
{
    /// <summary>Number of Image XObjects or inline images referenced on this page.</summary>
    public int ImageObjectCount { get; init; }

    /// <summary>Number of vector path stroke/fill drawing operators on this page (chart/diagram indicator).</summary>
    public int VectorGraphicOpCount { get; init; }

    /// <summary>True when this page appears scanned or chart/image-heavy and should retain image input.</summary>
    public bool RequiresImageInput { get; init; }

    /// <summary>Short machine-readable reason explaining why image input is recommended, if flagged.</summary>
    public string? ImageInputReason { get; init; }
}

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
    public List<ExtractedDocumentPage> Pages { get; } = [];
    public int PageCount => Pages.Count;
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
        target.Pages.AddRange(source.Pages);
        target.Fonts.AddRange(source.Fonts);
        target.Findings.AddRange(source.Findings);
        target.Warnings.AddRange(source.Warnings);
        return target;
    }
}
