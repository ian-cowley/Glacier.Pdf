namespace Glacier.Pdf.Markdown;

using Glacier.Pdf.Documents;

/// <summary>
/// Options controlling conversion of PDF, HTML, and text-based documents to agent-ready Markdown.
/// </summary>
public sealed class DocumentMarkdownOptions
{
    /// <summary>Optional extraction and sanitization options forwarded to PDF/HTML extractors.</summary>
    public DocumentExtractionOptions? ExtractionOptions { get; init; }

    /// <summary>Optional 1-based inclusive starting page number (PDF only).</summary>
    public int? StartPage { get; init; }

    /// <summary>Optional 1-based inclusive ending page number (PDF only).</summary>
    public int? EndPage { get; init; }

    /// <summary>Prepends YAML frontmatter with source metadata and estimated token savings. Default is <see langword="true"/>.</summary>
    public bool IncludeFrontmatter { get; init; } = true;

    /// <summary>Emits <c>## Page N</c> separators for multi-page PDF documents. Default is <see langword="true"/>.</summary>
    public bool IncludePageHeaders { get; init; } = true;

    /// <summary>Optional maximum character budget for the returned Markdown payload.</summary>
    public int? MaxCharacters { get; init; }
}

/// <summary>
/// Result of converting a document into sanitized Markdown alongside token-savings estimates.
/// </summary>
public sealed class DocumentMarkdownResult
{
    public required string Markdown { get; init; }
    public required string SourceKind { get; init; }
    public int PageCount { get; init; }
    public int IncludedPageCount { get; init; }
    public bool Truncated { get; init; }
    public int EstimatedMarkdownTokens { get; init; }
    public int EstimatedRawTokens { get; init; }
    public double EstimatedTokenSavingsPercent { get; init; }
    /// <summary>1-based page numbers flagged as scanned or chart/image-heavy where image input should be retained.</summary>
    public IReadOnlyList<int> PagesRequiringImageInput { get; init; } = [];
    public DocumentExtractionResult? Extraction { get; init; }
}
