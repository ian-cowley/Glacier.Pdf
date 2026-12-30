namespace Glacier.Pdf.Markdown;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Glacier.Pdf.Documents;
using Glacier.Scrape.Dom;
using Glacier.Scrape.Extract;
using Glacier.Scrape.Sanitization;

/// <summary>
/// Zero-Python, Native AOT document-to-Markdown converter supporting PDF (with visual glyph recovery),
/// HTML (via <see cref="HtmlToMarkdownConverter"/>), CSV, TSV, JSON, XML, and plain text/Markdown.
/// </summary>
public static class DocumentMarkdownConverter
{
    private const int EstimatedRawPdfTokensPerPage = 4500;
    private static readonly char[] BulletChars = ['•', '◦', '▪', '▫', '●', '‣', '\u0095'];

    /// <summary>
    /// Converts a local file into sanitized Markdown, dispatching based on its file extension.
    /// </summary>
    public static DocumentMarkdownResult ConvertFile(string path, DocumentMarkdownOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("File path must not be empty.", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException($"Input file not found: {path}", path);

        options ??= new DocumentMarkdownOptions();
        string fullPath = Path.GetFullPath(path);
        string sourceName = Path.GetFileName(fullPath);
        string ext = Path.GetExtension(fullPath).ToLowerInvariant();

        return ext switch
        {
            ".pdf" => ConvertPdfBytes(File.ReadAllBytes(fullPath), sourceName, options),
            ".html" or ".htm" or ".xhtml" => ConvertHtmlFile(fullPath, sourceName, options),
            ".csv" => ConvertDelimited(File.ReadAllText(fullPath, Encoding.UTF8), ',', "CSV", sourceName, options),
            ".tsv" => ConvertDelimited(File.ReadAllText(fullPath, Encoding.UTF8), '\t', "TSV", sourceName, options),
            ".json" => ConvertCodeDocument(File.ReadAllText(fullPath, Encoding.UTF8), "json", "JSON", sourceName, options),
            ".xml" or ".svg" => ConvertCodeDocument(File.ReadAllText(fullPath, Encoding.UTF8), "xml", "XML", sourceName, options),
            ".md" or ".markdown" => ConvertTextDocument(File.ReadAllText(fullPath, Encoding.UTF8), "MARKDOWN", sourceName, options),
            ".txt" or ".log" => ConvertTextDocument(File.ReadAllText(fullPath, Encoding.UTF8), "TEXT", sourceName, options),
            _ => throw new NotSupportedException(
                $"Unsupported file extension '{ext}'. Supported formats: .pdf, .html, .htm, .xhtml, .csv, .tsv, .json, .xml, .svg, .md, .markdown, .txt, .log."),
        };
    }

    /// <summary>
    /// Converts raw PDF bytes into structured, sanitized Markdown.
    /// </summary>
    public static DocumentMarkdownResult ConvertPdfBytes(
        byte[] pdfBytes,
        string? sourceName = null,
        DocumentMarkdownOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(pdfBytes);
        options ??= new DocumentMarkdownOptions();
        DocumentExtractionOptions extractOpts = options.ExtractionOptions ?? new DocumentExtractionOptions();
        DocumentExtractionResult extraction = PdfTextExtractor.ExtractBytes(pdfBytes, extractOpts);

        ValidatePageRange(options.StartPage, options.EndPage);

        int totalPages = extraction.PageCount;
        List<ExtractedDocumentPage> selectedPages;
        if (totalPages == 0)
        {
            selectedPages = [];
        }
        else
        {
            int start = options.StartPage ?? 1;
            int end = Math.Min(options.EndPage ?? totalPages, totalPages);
            if (start > totalPages)
            {
                extraction.Warnings.Add($"Requested start_page {start} exceeds document page count ({totalPages}).");
                selectedPages = [];
            }
            else
            {
                selectedPages = extraction.Pages
                    .Where(p => p.PageNumber >= start && p.PageNumber <= end)
                    .OrderBy(p => p.PageNumber)
                    .ToList();
            }
        }

        string body = BuildPdfMarkdownBody(selectedPages, totalPages, options);
        if (string.IsNullOrEmpty(body) && totalPages == 0 && !string.IsNullOrWhiteSpace(extraction.ExtractedText))
        {
            body = extraction.ExtractedText.Trim();
        }

        int includedPages = selectedPages.Count > 0 ? selectedPages.Count : (totalPages == 0 && !string.IsNullOrEmpty(body) ? 1 : 0);
        int rawTokens = includedPages > 0 ? includedPages * EstimatedRawPdfTokensPerPage : EstimateTokens(pdfBytes.Length);
        List<int> imageInputPages = selectedPages
            .Where(static p => p.RequiresImageInput)
            .Select(static p => p.PageNumber)
            .ToList();

        return FinalizeResult(
            body,
            sourceKind: "PDF",
            sourceName: sourceName ?? "document.pdf",
            pageCount: totalPages,
            includedPageCount: includedPages,
            rawTokens: rawTokens,
            options: options,
            extraction: extraction,
            pagesRequiringImageInput: imageInputPages);
    }

    /// <summary>
    /// Converts HTML markup into sanitized Markdown using <see cref="HtmlDocumentTextExtractor"/>
    /// and <see cref="HtmlToMarkdownConverter"/>.
    /// </summary>
    public static DocumentMarkdownResult ConvertHtml(
        string html,
        string? sourceName = null,
        DocumentMarkdownOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(html);
        options ??= new DocumentMarkdownOptions();
        DocumentExtractionOptions extractOpts = options.ExtractionOptions ?? new DocumentExtractionOptions();
        DocumentExtractionResult extraction = HtmlDocumentTextExtractor.ExtractHtml(html, extractOpts);

        string htmlForMarkdown = !string.IsNullOrWhiteSpace(extraction.SanitizedHtml)
            ? extraction.SanitizedHtml
            : extraction.ExtractedText;

        string body;
        if (!string.IsNullOrWhiteSpace(extraction.SanitizedHtml))
        {
            CompactHtmlDocument doc = CompactHtmlDocument.Parse(htmlForMarkdown);
            MarkdownDocumentResult mdRes = HtmlToMarkdownConverter.ConvertWithMetadata(
                doc,
                new MarkdownOptions
                {
                    IncludeYamlFrontmatter = false,
                    PreserveTablesAsGfm = true,
                    StripBoilerplateTags = extractOpts.RemoveHiddenText,
                    PreservePolicyNotices = extractOpts.PreservePolicyNotices,
                    RemoveStealthUnicode = true,
                });
            body = mdRes.Markdown.Trim();
        }
        else
        {
            body = extraction.ExtractedText.Trim();
        }

        return FinalizeResult(
            body,
            sourceKind: "HTML",
            sourceName: sourceName ?? "document.html",
            pageCount: 1,
            includedPageCount: 1,
            rawTokens: EstimateTokens(html.Length),
            options: options,
            extraction: extraction);
    }

    /// <summary>
    /// Converts delimited text (CSV or TSV) into a GFM Markdown table.
    /// </summary>
    public static DocumentMarkdownResult ConvertDelimited(
        string text,
        char delimiter,
        string sourceKind,
        string? sourceName = null,
        DocumentMarkdownOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        options ??= new DocumentMarkdownOptions();
        DocumentExtractionOptions extractOpts = options.ExtractionOptions ?? new DocumentExtractionOptions();

        TextSanitizationResult sanitized = SanitizeText(text, extractOpts.PreservePolicyNotices);
        List<List<string>> rows = ParseDelimitedRows(sanitized.SanitizedText, delimiter);
        string body = FormatGfmTable(rows);

        var syntheticExtraction = new DocumentExtractionResult
        {
            ExtractedText = sanitized.SanitizedText,
            SourceKind = sourceKind,
            PolicyNoticeDetected = sanitized.PolicyNoticeDetected,
        };
        syntheticExtraction.Findings.AddRange(sanitized.Findings);

        return FinalizeResult(
            body,
            sourceKind: sourceKind,
            sourceName: sourceName ?? $"data.{sourceKind.ToLowerInvariant()}",
            pageCount: 1,
            includedPageCount: 1,
            rawTokens: EstimateTokens(text.Length),
            options: options,
            extraction: syntheticExtraction);
    }

    private static DocumentMarkdownResult ConvertHtmlFile(string fullPath, string sourceName, DocumentMarkdownOptions options)
    {
        DocumentExtractionOptions? incoming = options.ExtractionOptions;
        DocumentExtractionOptions effectiveExtract = new()
        {
            ReferenceFontBytes = incoming?.ReferenceFontBytes,
            ReferenceBank = incoming?.ReferenceBank,
            ForceVisualRecovery = incoming?.ForceVisualRecovery ?? false,
            RemoveHiddenText = incoming?.RemoveHiddenText ?? true,
            PreservePolicyNotices = incoming?.PreservePolicyNotices ?? true,
            BaseDirectory = incoming?.BaseDirectory ?? Path.GetDirectoryName(fullPath),
            AllowLocalFileResolution = incoming?.AllowLocalFileResolution ?? false,
        };

        DocumentMarkdownOptions effectiveOpts = new()
        {
            ExtractionOptions = effectiveExtract,
            StartPage = options.StartPage,
            EndPage = options.EndPage,
            IncludeFrontmatter = options.IncludeFrontmatter,
            IncludePageHeaders = options.IncludePageHeaders,
            MaxCharacters = options.MaxCharacters,
        };

        return ConvertHtml(File.ReadAllText(fullPath, Encoding.UTF8), sourceName, effectiveOpts);
    }

    private static DocumentMarkdownResult ConvertCodeDocument(
        string text,
        string fenceLanguage,
        string sourceKind,
        string sourceName,
        DocumentMarkdownOptions options)
    {
        DocumentExtractionOptions extractOpts = options.ExtractionOptions ?? new DocumentExtractionOptions();
        TextSanitizationResult sanitized = SanitizeText(text, extractOpts.PreservePolicyNotices);
        string trimmed = sanitized.SanitizedText.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        string fence = PickFence(trimmed);
        string body = trimmed.Length == 0 ? string.Empty : $"{fence}{fenceLanguage}\n{trimmed}\n{fence}";

        var extraction = new DocumentExtractionResult
        {
            ExtractedText = sanitized.SanitizedText,
            SourceKind = sourceKind,
            PolicyNoticeDetected = sanitized.PolicyNoticeDetected,
        };
        extraction.Findings.AddRange(sanitized.Findings);

        return FinalizeResult(
            body,
            sourceKind: sourceKind,
            sourceName: sourceName,
            pageCount: 1,
            includedPageCount: 1,
            rawTokens: EstimateTokens(text.Length),
            options: options,
            extraction: extraction);
    }

    private static DocumentMarkdownResult ConvertTextDocument(
        string text,
        string sourceKind,
        string sourceName,
        DocumentMarkdownOptions options)
    {
        DocumentExtractionOptions extractOpts = options.ExtractionOptions ?? new DocumentExtractionOptions();
        TextSanitizationResult sanitized = SanitizeText(text, extractOpts.PreservePolicyNotices);
        string body = CollapseBlankLines(sanitized.SanitizedText).Trim();

        var extraction = new DocumentExtractionResult
        {
            ExtractedText = sanitized.SanitizedText,
            SourceKind = sourceKind,
            PolicyNoticeDetected = sanitized.PolicyNoticeDetected,
        };
        extraction.Findings.AddRange(sanitized.Findings);

        return FinalizeResult(
            body,
            sourceKind: sourceKind,
            sourceName: sourceName,
            pageCount: 1,
            includedPageCount: 1,
            rawTokens: EstimateTokens(text.Length),
            options: options,
            extraction: extraction);
    }

    private static string BuildPdfMarkdownBody(
        List<ExtractedDocumentPage> pages,
        int totalPageCount,
        DocumentMarkdownOptions options)
    {
        if (pages.Count == 0)
            return string.Empty;

        var allLines = pages.SelectMany(static p => p.Lines).Where(static l => l.Text.Length > 0).ToList();
        if (allLines.Count == 0)
        {
            return string.Join("\n\n", pages.Select(p =>
            {
                string t = p.Text.Trim();
                if (options.IncludePageHeaders && totalPageCount > 1)
                    return $"## Page {p.PageNumber}\n\n{t}".TrimEnd();
                return t;
            }).Where(static s => s.Length > 0));
        }

        double bodySize = ComputeMedianFontSize(allLines);
        int monoCount = allLines.Count(static l => l.IsMonospace);
        bool enableCodeFences = allLines.Count >= 2 && (double)monoCount / allLines.Count < 0.80;

        var sb = new StringBuilder();
        bool showPageHeaders = options.IncludePageHeaders && totalPageCount > 1;

        for (int pIdx = 0; pIdx < pages.Count; pIdx++)
        {
            ExtractedDocumentPage page = pages[pIdx];
            if (pIdx > 0)
                sb.Append("\n\n");

            if (showPageHeaders)
                sb.Append("## Page ").Append(page.PageNumber).Append("\n\n");

            if (page.Lines.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(page.Text))
                    sb.Append(page.Text.Trim());
                continue;
            }

            bool firstBlock = true;
            for (int i = 0; i < page.Lines.Count; i++)
            {
                ExtractedTextLine line = page.Lines[i];
                if (enableCodeFences && line.IsMonospace)
                {
                    int runEnd = i;
                    while (runEnd + 1 < page.Lines.Count && page.Lines[runEnd + 1].IsMonospace)
                        runEnd++;

                    if (runEnd > i)
                    {
                        if (!firstBlock) sb.Append("\n\n");
                        string block = string.Join("\n", page.Lines.Skip(i).Take(runEnd - i + 1).Select(static l => l.Text));
                        string fence = PickFence(block);
                        sb.Append(fence).Append('\n').Append(block).Append('\n').Append(fence);
                        firstBlock = false;
                        i = runEnd;
                        continue;
                    }
                }

                string formatted = FormatPdfLine(line, bodySize, showPageHeaders);
                if (!firstBlock)
                {
                    bool isListItem = formatted.StartsWith("- ", StringComparison.Ordinal) || StartsWithOrderedListMarker(formatted);
                    bool prevWasList = i > 0 && IsListLine(page.Lines[i - 1].Text);
                    sb.Append(isListItem && prevWasList ? "\n" : "\n\n");
                }
                sb.Append(formatted);
                firstBlock = false;
            }
        }

        return CollapseBlankLines(sb.ToString()).Trim();
    }

    private static string FormatPdfLine(ExtractedTextLine line, double bodySize, bool pageHeadersEnabled)
    {
        string text = line.Text.Trim();
        if (text.Length == 0) return string.Empty;

        string normalized = NormalizeBulletPrefix(text);
        if (!ReferenceEquals(normalized, text))
            return normalized;

        if (StartsWithOrderedListMarker(text))
            return text;

        bool headingCandidate = text.Length is >= 2 and <= 120 &&
                                !text.EndsWith(',') &&
                                !text.EndsWith(';');

        if (headingCandidate && bodySize > 0)
        {
            // When ## Page N headers are emitted, push document headings down one level only? Keep clean # / ## / ### hierarchy.
            if (line.FontSize >= bodySize * 1.55)
                return $"# {text}";
            if (line.FontSize >= bodySize * 1.25)
                return pageHeadersEnabled ? $"### {text}" : $"## {text}";
            if (line.FontSize >= bodySize * 1.12 ||
                (line.IsBold && line.FontSize >= bodySize * 1.05 && text.Length <= 80 && !text.EndsWith('.')))
                return "### " + text;
        }

        return text;
    }

    private static string NormalizeBulletPrefix(string text)
    {
        if (text.Length >= 2)
        {
            char first = text[0];
            if (Array.IndexOf(BulletChars, first) >= 0)
            {
                string rest = text[1..].TrimStart();
                return rest.Length > 0 ? "- " + rest : text;
            }
            if ((first == '–' || first == '—') && char.IsWhiteSpace(text[1]))
            {
                string rest = text[1..].TrimStart();
                return rest.Length > 0 ? "- " + rest : text;
            }
        }
        return text;
    }

    private static bool IsListLine(string text)
    {
        string trimmed = text.TrimStart();
        if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            return true;
        if (trimmed.Length >= 2 && Array.IndexOf(BulletChars, trimmed[0]) >= 0)
            return true;
        return StartsWithOrderedListMarker(trimmed);
    }

    private static bool StartsWithOrderedListMarker(string text)
    {
        int i = 0;
        while (i < text.Length && i < 4 && char.IsDigit(text[i]))
            i++;
        return i > 0 && i + 1 < text.Length && (text[i] == '.' || text[i] == ')') && text[i + 1] == ' ';
    }

    private static double ComputeMedianFontSize(List<ExtractedTextLine> lines)
    {
        var sizes = lines.Select(static l => Math.Round(l.FontSize, 1))
                         .Where(static s => s > 0)
                         .OrderBy(static s => s)
                         .ToList();
        if (sizes.Count == 0) return 12.0;
        int mid = sizes.Count / 2;
        return sizes.Count % 2 == 1 ? sizes[mid] : (sizes[mid - 1] + sizes[mid]) * 0.5;
    }

    private static DocumentMarkdownResult FinalizeResult(
        string body,
        string sourceKind,
        string sourceName,
        int pageCount,
        int includedPageCount,
        int rawTokens,
        DocumentMarkdownOptions options,
        DocumentExtractionResult extraction,
        IReadOnlyList<int>? pagesRequiringImageInput = null)
    {
        IReadOnlyList<int> imagePages = pagesRequiringImageInput ?? [];
        string workingBody = body;
        bool truncated = false;
        if (options.MaxCharacters is int maxChars && maxChars > 0 && workingBody.Length > maxChars)
        {
            int originalLen = workingBody.Length;
            int cut = maxChars;
            int lastNewline = workingBody.LastIndexOf('\n', maxChars);
            if (lastNewline > maxChars / 2)
                cut = lastNewline;
            string marker = $"\n\n<!-- truncated: {originalLen} chars -> {cut} chars -->";
            workingBody = workingBody[..cut].TrimEnd() + marker;
            truncated = true;
        }

        int mdTokens = EstimateTokens(workingBody.Length);
        double savingsPct = rawTokens > 0
            ? Math.Round(Math.Max(0.0, (1.0 - (double)mdTokens / rawTokens) * 100.0), 1)
            : 0.0;

        string finalMarkdown = workingBody;
        if (options.IncludeFrontmatter)
        {
            var fm = new StringBuilder();
            fm.AppendLine("---");
            fm.Append("source: ").AppendLine(QuoteYaml(sourceName));
            fm.Append("format: ").AppendLine(sourceKind.ToLowerInvariant());
            fm.Append("pages: ").AppendLine(includedPageCount.ToString(CultureInfo.InvariantCulture));
            fm.Append("estimated_markdown_tokens: ").AppendLine(mdTokens.ToString(CultureInfo.InvariantCulture));
            fm.Append("estimated_raw_tokens: ").AppendLine(rawTokens.ToString(CultureInfo.InvariantCulture));
            fm.Append("estimated_token_savings_pct: ").AppendLine(savingsPct.ToString("0.0", CultureInfo.InvariantCulture));
            fm.Append("has_remapped_fonts: ").AppendLine(extraction.HasRemappedFonts ? "true" : "false");
            fm.Append("policy_notice_detected: ").AppendLine(extraction.PolicyNoticeDetected ? "true" : "false");
            if (imagePages.Count > 0)
            {
                fm.Append("image_input_pages: [")
                  .Append(string.Join(", ", imagePages.Select(static p => p.ToString(CultureInfo.InvariantCulture))))
                  .AppendLine("]");
            }
            if (truncated)
                fm.AppendLine("truncated: true");
            fm.AppendLine("---");
            finalMarkdown = string.IsNullOrEmpty(workingBody)
                ? fm.ToString().TrimEnd()
                : fm.Append('\n').Append(workingBody).ToString();
        }

        return new DocumentMarkdownResult
        {
            Markdown = finalMarkdown,
            SourceKind = sourceKind,
            PageCount = pageCount,
            IncludedPageCount = includedPageCount,
            Truncated = truncated,
            EstimatedMarkdownTokens = mdTokens,
            EstimatedRawTokens = rawTokens,
            EstimatedTokenSavingsPercent = savingsPct,
            PagesRequiringImageInput = imagePages,
            Extraction = extraction,
        };
    }

    private static TextSanitizationResult SanitizeText(string text, bool preservePolicyNotices)
    {
        return TextSanitizer.Sanitize(
            text,
            new TextSanitizationOptions
            {
                RemoveStealthUnicode = true,
                DetectPolicyNotices = true,
                PreservePolicyNotices = preservePolicyNotices,
            });
    }

    private static void ValidatePageRange(int? startPage, int? endPage)
    {
        if (startPage is < 1)
            throw new ArgumentOutOfRangeException(nameof(startPage), "start_page must be >= 1.");
        if (endPage is < 1)
            throw new ArgumentOutOfRangeException(nameof(endPage), "end_page must be >= 1.");
        if (startPage.HasValue && endPage.HasValue && endPage.Value < startPage.Value)
            throw new ArgumentException("end_page must be greater than or equal to start_page.");
    }

    private static int EstimateTokens(int charCount) =>
        charCount <= 0 ? 0 : (int)Math.Ceiling(charCount / 4.0);

    private static string PickFence(string content)
    {
        int maxRun = 0;
        int cur = 0;
        foreach (char c in content)
        {
            if (c == '`')
            {
                cur++;
                if (cur > maxRun) maxRun = cur;
            }
            else
            {
                cur = 0;
            }
        }
        return new string('`', Math.Max(3, maxRun + 1));
    }

    private static string QuoteYaml(string value)
    {
        string escaped = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static string CollapseBlankLines(string text)
    {
        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(normalized.Length);
        int newlineRun = 0;
        foreach (char c in normalized)
        {
            if (c == '\n')
            {
                newlineRun++;
                if (newlineRun <= 2) sb.Append('\n');
            }
            else
            {
                newlineRun = 0;
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static List<List<string>> ParseDelimitedRows(string input, char delimiter)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < input.Length && input[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cell.Append(c);
                }
            }
            else
            {
                if (c == '"' && cell.Length == 0)
                {
                    inQuotes = true;
                }
                else if (c == delimiter)
                {
                    row.Add(cell.ToString());
                    cell.Clear();
                }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < input.Length && input[i + 1] == '\n')
                        i++;
                    row.Add(cell.ToString());
                    cell.Clear();
                    if (row.Any(static s => s.Length > 0))
                        rows.Add(row);
                    row = [];
                }
                else
                {
                    cell.Append(c);
                }
            }
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            if (row.Any(static s => s.Length > 0))
                rows.Add(row);
        }

        return rows;
    }

    private static string FormatGfmTable(List<List<string>> rows)
    {
        if (rows.Count == 0)
            return string.Empty;

        int cols = rows.Max(static r => r.Count);
        var sb = new StringBuilder();

        void AppendRow(List<string> row)
        {
            sb.Append('|');
            for (int c = 0; c < cols; c++)
            {
                string val = c < row.Count ? row[c] : string.Empty;
                string escaped = val
                    .Replace("\r\n", " ", StringComparison.Ordinal)
                    .Replace("\n", " ", StringComparison.Ordinal)
                    .Replace("\r", " ", StringComparison.Ordinal)
                    .Replace("|", "\\|", StringComparison.Ordinal)
                    .Trim();
                sb.Append(' ').Append(escaped).Append(" |");
            }
            sb.Append('\n');
        }

        AppendRow(rows[0]);
        sb.Append('|');
        for (int c = 0; c < cols; c++)
            sb.Append(" --- |");
        sb.Append('\n');

        for (int r = 1; r < rows.Count; r++)
            AppendRow(rows[r]);

        return sb.ToString().TrimEnd('\n');
    }
}
