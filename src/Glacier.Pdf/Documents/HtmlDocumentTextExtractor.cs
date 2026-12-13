namespace Glacier.Pdf.Documents;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Glacier.Pdf.Recognition;
using Glacier.Scrape.Dom;
using Glacier.Scrape.Sanitization;

/// <summary>
/// Parses HTML + CSS <c>@font-face</c> documents via <see cref="CompactHtmlDocument"/>,
/// sanitizes hidden DOM/CSS elements and scripts, and visually recovers remapped web fonts (TTF, OTF, WOFF1, WOFF2).
/// </summary>
public static partial class HtmlDocumentTextExtractor
{
    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "section", "article", "header", "footer", "main", "aside", "blockquote",
        "pre", "li", "tr", "h1", "h2", "h3", "h4", "h5", "h6", "hr"
    };

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
    };

    private static readonly HashSet<string> SanitizedEventAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "oncopy", "oncut", "oncontextmenu", "onselectstart", "onkeydown"
    };

    public static DocumentExtractionResult ExtractFile(string htmlPath, DocumentExtractionOptions? options = null)
    {
        string html = File.ReadAllText(htmlPath, Encoding.UTF8);
        DocumentExtractionOptions effective = new()
        {
            ReferenceFontBytes = options?.ReferenceFontBytes,
            ReferenceBank = options?.ReferenceBank,
            ForceVisualRecovery = options?.ForceVisualRecovery ?? false,
            RemoveHiddenText = options?.RemoveHiddenText ?? true,
            PreservePolicyNotices = options?.PreservePolicyNotices ?? true,
            BaseDirectory = options?.BaseDirectory ?? Path.GetDirectoryName(Path.GetFullPath(htmlPath)),
        };
        return ExtractHtml(html, effective);
    }

    public static DocumentExtractionResult ExtractHtml(string html, DocumentExtractionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(html);
        options ??= new DocumentExtractionOptions();
        ReferenceFontBank bank = options.ResolveBank();

        CompactHtmlDocument doc = CompactHtmlDocument.Parse(html);

        var result = new DocumentExtractionResult
        {
            ExtractedText = string.Empty,
            SourceKind = "HTML",
        };

        var cssBlocks = new List<string>();
        int bodyNodeId = -1;

        for (int id = 1; id < doc.NodeCount; id++)
        {
            if (doc.GetKind(id) != CompactNodeKind.Element) continue;
            ReadOnlySpan<char> tag = doc.GetTagName(id);

            if (bodyNodeId < 0 && tag.Equals("body", StringComparison.OrdinalIgnoreCase))
            {
                bodyNodeId = id;
            }
            else if (tag.Equals("style", StringComparison.OrdinalIgnoreCase))
            {
                int child = doc.GetFirstChildId(id);
                while (child >= 0)
                {
                    if (doc.GetKind(child) == CompactNodeKind.Text)
                    {
                        cssBlocks.Add(doc.GetRawTextSpan(child).ToString());
                    }
                    child = doc.GetNextSiblingId(child);
                }
            }
            else if (!string.IsNullOrWhiteSpace(options.BaseDirectory) &&
                     tag.Equals("link", StringComparison.OrdinalIgnoreCase) &&
                     doc.TryGetAttribute(id, "rel", out var relVal) &&
                     relVal.Contains("stylesheet", StringComparison.OrdinalIgnoreCase) &&
                     doc.TryGetAttribute(id, "href", out var hrefVal) &&
                     !hrefVal.IsEmpty &&
                     !hrefVal.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                string fullCssPath = Path.GetFullPath(Path.Combine(options.BaseDirectory, hrefVal.ToString()));
                if (File.Exists(fullCssPath))
                {
                    cssBlocks.Add(File.ReadAllText(fullCssPath, Encoding.UTF8));
                }
            }
        }

        string combinedCss = cssBlocks.Count > 0 ? string.Join("\n", cssBlocks) : string.Empty;
        var fontsByFamily = string.IsNullOrEmpty(combinedCss)
            ? new Dictionary<string, HtmlFontEntry>(StringComparer.OrdinalIgnoreCase)
            : ExtractAndClassifyFonts(combinedCss, options, bank, result);
        var selectorRules = string.IsNullOrEmpty(combinedCss)
            ? []
            : ParseSimpleCssRules(combinedCss);

        bool[] removedNodes = new bool[doc.NodeCount];
        if (options.RemoveHiddenText)
        {
            MarkSanitizedNodesAndHandlers(doc, selectorRules, removedNodes, result);
        }

        int traversalRoot = bodyNodeId >= 0 ? bodyNodeId : 0;
        var bodyTextNodes = new List<int>();
        CollectBodyTextNodes(doc, traversalRoot, removedNodes, bodyTextNodes);

        var nodeFontAssignments = new Dictionary<int, HtmlFontEntry>();
        var tokensByFont = new Dictionary<HtmlFontEntry, List<DocumentGlyphToken>>();
        HtmlFontEntry? primaryRemapped = fontsByFamily.Values.FirstOrDefault(static f => f.Classification.HasRemappedCmap);
        int stealthCount = 0;

        foreach (int textId in bodyTextNodes)
        {
            ReadOnlySpan<char> textSpan = doc.GetRawTextSpan(textId);
            int parentId = doc.GetParentId(textId);
            HtmlFontEntry? assigned = ResolveFontForElement(doc, parentId, fontsByFamily, selectorRules);

            if (assigned is null && primaryRemapped is not null)
            {
                foreach (Rune rune in textSpan.EnumerateRunes())
                {
                    if (GlyphClassifier.IsPrivateUseCodePoint(rune.Value) &&
                        primaryRemapped.Classification.ParsedFont.CodePointToGlyphId.ContainsKey(rune.Value))
                    {
                        assigned = primaryRemapped;
                        break;
                    }
                }
            }

            if (assigned is null) continue;
            if (!assigned.Classification.HasRemappedCmap && !options.ForceVisualRecovery) continue;

            nodeFontAssignments[textId] = assigned;
            if (!tokensByFont.TryGetValue(assigned, out var tokenList))
            {
                tokenList = [];
                tokensByFont[assigned] = tokenList;
            }

            if (tokenList.Count > 0)
            {
                tokenList.Add(new DocumentGlyphToken(null, " "));
            }

            foreach (Rune rune in textSpan.EnumerateRunes())
            {
                if (TextSanitizer.IsStealthControlChar(rune.Value))
                {
                    stealthCount++;
                    continue;
                }
                if (assigned.Classification.ParsedFont.CodePointToGlyphId.TryGetValue(rune.Value, out ushort gid))
                {
                    tokenList.Add(new DocumentGlyphToken(gid, string.Empty));
                }
                else
                {
                    tokenList.Add(new DocumentGlyphToken(null, rune.ToString()));
                }
            }
        }

        if (stealthCount > 0)
        {
            result.Findings.Add(new SanitizationFinding(
                SanitizationCategory.StealthUnicode,
                $"Removed {stealthCount} zero-width/bidi/soft-hyphen control character(s) from HTML text.",
                $"{stealthCount} chars",
                Removed: true));
        }

        foreach (var (fontEntry, tokens) in tokensByFont)
        {
            ContextualGlyphRefiner.Refine(tokens, fontEntry.Classification.Predictions);
        }

        var nodeSanitizeOpts = new TextSanitizationOptions
        {
            RemoveStealthUnicode = true,
            DetectPolicyNotices = false,
            PreservePolicyNotices = true,
        };

        var rewrittenTexts = new Dictionary<int, string>(nodeFontAssignments.Count);
        foreach (var (textId, fontEntry) in nodeFontAssignments)
        {
            ReadOnlySpan<char> raw = doc.GetRawTextSpan(textId);
            var sb = new StringBuilder(raw.Length);
            foreach (Rune rune in raw.EnumerateRunes())
            {
                if (TextSanitizer.IsStealthControlChar(rune.Value)) continue;

                if (fontEntry.Classification.ParsedFont.CodePointToGlyphId.TryGetValue(rune.Value, out ushort gid))
                {
                    string decoded = fontEntry.Classification.GetResolvedText(gid);
                    sb.Append(string.IsNullOrEmpty(decoded) ? rune.ToString() : decoded);
                }
                else
                {
                    sb.Append(rune.ToString());
                }
            }

            TextSanitizationResult nodeSanitized = TextSanitizer.Sanitize(sb.ToString(), nodeSanitizeOpts);
            rewrittenTexts[textId] = nodeSanitized.SanitizedText;
        }

        string rawExtracted = ExtractStructuredText(doc, traversalRoot, removedNodes, rewrittenTexts);
        TextSanitizationResult finalSanitized = TextSanitizer.Sanitize(
            rawExtracted,
            new TextSanitizationOptions
            {
                RemoveStealthUnicode = true,
                DetectPolicyNotices = true,
                PreservePolicyNotices = options.PreservePolicyNotices,
            });
        result.Findings.AddRange(finalSanitized.Findings);

        string cleanedHtml = SerializeCleanHtml(doc, removedNodes, rewrittenTexts, fontsByFamily, options.RemoveHiddenText);

        return new DocumentExtractionResult
        {
            ExtractedText = finalSanitized.SanitizedText,
            SanitizedHtml = cleanedHtml,
            SourceKind = "HTML",
            PolicyNoticeDetected = finalSanitized.PolicyNoticeDetected,
        }.WithCopiedDiagnosticsFrom(result);
    }

    private static Dictionary<string, HtmlFontEntry> ExtractAndClassifyFonts(
        string css,
        DocumentExtractionOptions options,
        ReferenceFontBank bank,
        DocumentExtractionResult result)
    {
        var map = new Dictionary<string, HtmlFontEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (Match ff in FontFaceRegex().Matches(css))
        {
            string block = ff.Value;
            string family = ExtractFamilyFromFontFace(block);
            if (string.IsNullOrWhiteSpace(family)) continue;

            byte[]? fontBytes = LoadFontBytesFromBlock(block, options.BaseDirectory, result.Warnings);
            if (fontBytes is null || fontBytes.Length == 0) continue;

            try
            {
                FontClassificationResult cls = GlyphClassifier.ClassifyFont(fontBytes, bank);
                int nonBlank = cls.Predictions.Values.Count(static p => !p.IsBlank);
                double meanConf = nonBlank > 0
                    ? cls.Predictions.Values.Where(static p => !p.IsBlank).Average(static p => p.Confidence)
                    : 1.0;

                result.Fonts.Add(new FontIntegrityReport(
                    family,
                    cls.ParsedFont.FamilyName,
                    cls.HasRemappedCmap,
                    cls.Calibration.IsMonospaced,
                    cls.ParsedFont.CodePointToGlyphId.Count,
                    cls.Predictions.Count,
                    cls.PuaRatio,
                    cls.MismatchRatio,
                    cls.InconsistentPostNameCount,
                    meanConf));

                map[family] = new HtmlFontEntry(family, cls);
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"Failed to classify @font-face '{family}': {ex.Message}");
            }
        }
        return map;
    }

    private static string ExtractFamilyFromFontFace(string block)
    {
        Match m = FontFamilyPropRegex().Match(block);
        return m.Success ? NormalizeFontName(m.Groups[1].Value) : string.Empty;
    }

    private static byte[]? LoadFontBytesFromBlock(string block, string? baseDir, List<string> warnings)
    {
        foreach (Match urlMatch in CssUrlRegex().Matches(block))
        {
            string uri = urlMatch.Groups[1].Value.Trim().Trim('\'', '"');
            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int b64Idx = uri.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
                if (b64Idx >= 0)
                {
                    return Convert.FromBase64String(uri[(b64Idx + 7)..]);
                }
            }
            else if (!string.IsNullOrWhiteSpace(baseDir) &&
                     !uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                     !uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                string cleanRel = uri.Split('?', '#')[0];
                string fullPath = Path.GetFullPath(Path.Combine(baseDir, cleanRel));
                if (File.Exists(fullPath))
                {
                    return File.ReadAllBytes(fullPath);
                }
                warnings.Add($"Referenced local font not found: {fullPath}");
            }
        }
        return null;
    }

    private static List<CssSimpleRule> ParseSimpleCssRules(string css)
    {
        string withoutFontFace = FontFaceRegex().Replace(css, string.Empty);
        var rules = new List<CssSimpleRule>();
        foreach (Match m in CssRuleRegex().Matches(withoutFontFace))
        {
            string selector = m.Groups[1].Value.Trim();
            string body = m.Groups[2].Value.Trim();
            if (string.IsNullOrEmpty(selector) || selector.StartsWith('@')) continue;

            bool isHiddenRule = HiddenCssRegex().IsMatch(body);
            foreach (string sub in selector.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                rules.Add(new CssSimpleRule(sub.Trim(), body, isHiddenRule));
            }
        }
        return rules;
    }

    private static void MarkSanitizedNodesAndHandlers(
        CompactHtmlDocument doc,
        List<CssSimpleRule> rules,
        bool[] removedNodes,
        DocumentExtractionResult result)
    {
        for (int id = 1; id < doc.NodeCount; id++)
        {
            if (doc.GetKind(id) != CompactNodeKind.Element) continue;

            int parent = doc.GetParentId(id);
            if (parent > 0 && removedNodes[parent])
            {
                removedNodes[id] = true;
                continue;
            }

            ReadOnlySpan<char> tag = doc.GetTagName(id);
            if (tag.Equals("script", StringComparison.OrdinalIgnoreCase))
            {
                removedNodes[id] = true;
                string preview = doc.GetInnerText(id).Trim();
                if (preview.Length > 100) preview = preview[..97] + "...";
                result.Findings.Add(new SanitizationFinding(
                    SanitizationCategory.ClipboardHijackScript,
                    "Removed <script> element.",
                    preview,
                    Removed: true));
                continue;
            }

            foreach (CompactAttributeSlice attr in doc.GetAttributeSlices(id))
            {
                ReadOnlySpan<char> attrSpan = doc.GetSlice(attr.NameStart, attr.NameLength);
                if (IsSanitizedEventAttribute(attrSpan))
                {
                    result.Findings.Add(new SanitizationFinding(
                        SanitizationCategory.ClipboardHijackScript,
                        $"Removed '{attrSpan.ToString().ToLowerInvariant()}' event attribute.",
                        $"<{tag.ToString().ToLowerInvariant()}>",
                        Removed: true));
                }
            }

            if (IsHiddenElement(doc, id, rules, out string reason))
            {
                removedNodes[id] = true;
                string preview = doc.GetInnerText(id).Trim();
                if (preview.Length > 100) preview = preview[..97] + "...";
                result.Findings.Add(new SanitizationFinding(
                    SanitizationCategory.HiddenDomElement,
                    reason,
                    preview,
                    Removed: true));
            }
        }
    }

    private static bool IsSanitizedEventAttribute(ReadOnlySpan<char> name) =>
        name.Equals("oncopy", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("oncut", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("oncontextmenu", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("onselectstart", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("onkeydown", StringComparison.OrdinalIgnoreCase);

    private static bool IsHiddenElement(CompactHtmlDocument doc, int nodeId, List<CssSimpleRule> rules, out string reason)
    {
        reason = string.Empty;
        if (doc.HasAttribute(nodeId, "hidden"))
        {
            reason = "HTML 'hidden' attribute";
            return true;
        }

        if (doc.TryGetAttribute(nodeId, "style", out var inline) && !inline.IsEmpty && HiddenCssRegex().IsMatch(inline))
        {
            reason = "Hidden CSS styling (display:none / visibility:hidden / opacity:0 / font-size:0 / clip / offscreen)";
            return true;
        }

        for (int i = 0; i < rules.Count; i++)
        {
            if (rules[i].IsHiddenRule && MatchesSimpleSelector(doc, nodeId, rules[i].Selector))
            {
                reason = "Hidden CSS styling (display:none / visibility:hidden / opacity:0 / font-size:0 / clip / offscreen)";
                return true;
            }
        }

        if (doc.TryGetAttribute(nodeId, "aria-hidden", out var aria) &&
            aria.Equals("true", StringComparison.OrdinalIgnoreCase) &&
            doc.GetInnerText(nodeId).Contains("AI", StringComparison.OrdinalIgnoreCase))
        {
            reason = "aria-hidden indirect directive element";
            return true;
        }

        return false;
    }

    private static string GetCombinedInlineAndRuleStyle(CompactHtmlDocument doc, int nodeId, List<CssSimpleRule> rules)
    {
        StringBuilder? sb = null;
        for (int i = 0; i < rules.Count; i++)
        {
            if (MatchesSimpleSelector(doc, nodeId, rules[i].Selector))
            {
                sb ??= new StringBuilder();
                sb.Append(rules[i].Body).Append(';');
            }
        }

        if (doc.TryGetAttribute(nodeId, "style", out var inline) && !inline.IsEmpty)
        {
            sb ??= new StringBuilder();
            sb.Append(inline);
        }

        return sb?.ToString() ?? string.Empty;
    }

    private static HtmlFontEntry? ResolveFontForElement(
        CompactHtmlDocument doc,
        int nodeId,
        Dictionary<string, HtmlFontEntry> fontsByFamily,
        List<CssSimpleRule> rules)
    {
        if (fontsByFamily.Count == 0) return null;

        for (int cur = nodeId; cur > 0; cur = doc.GetParentId(cur))
        {
            string style = GetCombinedInlineAndRuleStyle(doc, cur, rules);
            if (string.IsNullOrEmpty(style)) continue;

            Match m = FontFamilyPropRegex().Match(style);
            if (m.Success)
            {
                foreach (string candidate in m.Groups[1].Value.Split(','))
                {
                    string clean = NormalizeFontName(candidate);
                    if (fontsByFamily.TryGetValue(clean, out HtmlFontEntry? entry))
                    {
                        return entry;
                    }
                }
            }
        }
        return null;
    }

    private static bool MatchesSimpleSelector(CompactHtmlDocument doc, int nodeId, string selector)
    {
        if (selector == "*") return true;
        if (selector.StartsWith('.'))
        {
            return HasClassToken(doc, nodeId, selector.AsSpan(1));
        }
        if (selector.StartsWith('#'))
        {
            return doc.TryGetAttribute(nodeId, "id", out var idVal) &&
                   idVal.Equals(selector.AsSpan(1), StringComparison.Ordinal);
        }

        int dotIdx = selector.IndexOf('.');
        if (dotIdx > 0 && !selector.Contains(' ') && !selector.Contains('>'))
        {
            return doc.GetTagName(nodeId).Equals(selector.AsSpan(0, dotIdx), StringComparison.OrdinalIgnoreCase) &&
                   HasClassToken(doc, nodeId, selector.AsSpan(dotIdx + 1));
        }

        if (!selector.Contains(' ') && !selector.Contains('>') && !selector.Contains(':'))
        {
            return doc.GetTagName(nodeId).Equals(selector, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool HasClassToken(CompactHtmlDocument doc, int nodeId, ReadOnlySpan<char> className)
    {
        if (!doc.TryGetAttribute(nodeId, "class", out var clsSpan) || clsSpan.IsEmpty)
        {
            return false;
        }

        int i = 0;
        while (i < clsSpan.Length)
        {
            while (i < clsSpan.Length && char.IsWhiteSpace(clsSpan[i])) i++;
            int start = i;
            while (i < clsSpan.Length && !char.IsWhiteSpace(clsSpan[i])) i++;
            if (i > start && clsSpan[start..i].Equals(className, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectBodyTextNodes(
        CompactHtmlDocument doc,
        int rootId,
        bool[] removedNodes,
        List<int> output)
    {
        void Walk(int nodeId)
        {
            if (nodeId > 0 && removedNodes[nodeId]) return;

            CompactNodeKind kind = doc.GetKind(nodeId);
            if (kind == CompactNodeKind.Element)
            {
                ReadOnlySpan<char> tag = doc.GetTagName(nodeId);
                if (tag.Equals("style", StringComparison.OrdinalIgnoreCase) ||
                    tag.Equals("script", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            else if (kind == CompactNodeKind.Text)
            {
                if (!doc.GetRawTextSpan(nodeId).IsWhiteSpace())
                {
                    output.Add(nodeId);
                }
                return;
            }

            int child = doc.GetFirstChildId(nodeId);
            while (child >= 0)
            {
                Walk(child);
                child = doc.GetNextSiblingId(child);
            }
        }

        Walk(rootId);
    }

    private static string ExtractStructuredText(
        CompactHtmlDocument doc,
        int rootId,
        bool[] removedNodes,
        Dictionary<int, string> rewrittenTexts)
    {
        var sb = new StringBuilder();

        void Walk(int nodeId)
        {
            if (nodeId > 0 && removedNodes[nodeId]) return;

            CompactNodeKind kind = doc.GetKind(nodeId);
            if (kind == CompactNodeKind.Element)
            {
                ReadOnlySpan<char> tag = doc.GetTagName(nodeId);
                if (tag.Equals("style", StringComparison.OrdinalIgnoreCase) ||
                    tag.Equals("script", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                if (tag.Equals("br", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append('\n');
                    return;
                }

                string tagStr = tag.ToString();
                bool isBlock = BlockTags.Contains(tagStr);
                if (isBlock && sb.Length > 0 && sb[^1] != '\n')
                {
                    sb.Append('\n');
                }

                int child = doc.GetFirstChildId(nodeId);
                while (child >= 0)
                {
                    Walk(child);
                    child = doc.GetNextSiblingId(child);
                }

                if (isBlock && sb.Length > 0 && sb[^1] != '\n')
                {
                    sb.Append('\n');
                }
            }
            else if (kind == CompactNodeKind.Text)
            {
                string raw = rewrittenTexts.TryGetValue(nodeId, out string? replacement)
                    ? replacement
                    : doc.GetRawTextSpan(nodeId).ToString();

                sb.Append(WhitespaceCollapseRegex().Replace(raw, " "));
            }
        }

        Walk(rootId);
        return sb.ToString();
    }

    private static string SerializeCleanHtml(
        CompactHtmlDocument doc,
        bool[] removedNodes,
        Dictionary<int, string> rewrittenTexts,
        Dictionary<string, HtmlFontEntry> fontsByFamily,
        bool stripHandlers)
    {
        var sb = new StringBuilder(1024);

        void Walk(int nodeId)
        {
            if (nodeId > 0 && removedNodes[nodeId]) return;

            CompactNodeKind kind = doc.GetKind(nodeId);
            switch (kind)
            {
                case CompactNodeKind.Document:
                    int docChild = doc.GetFirstChildId(nodeId);
                    while (docChild >= 0)
                    {
                        Walk(docChild);
                        docChild = doc.GetNextSiblingId(docChild);
                    }
                    break;

                case CompactNodeKind.Element:
                {
                    string tagName = doc.GetTagName(nodeId).ToString();
                    sb.Append('<').Append(tagName);
                    foreach (CompactAttributeSlice attr in doc.GetAttributeSlices(nodeId))
                    {
                        string aName = doc.GetSlice(attr.NameStart, attr.NameLength).ToString();
                        if (stripHandlers && SanitizedEventAttributes.Contains(aName))
                        {
                            continue;
                        }
                        sb.Append(' ').Append(aName);
                        if (attr.HasValue)
                        {
                            string aVal = doc.GetSlice(attr.ValueStart, attr.ValueLength).ToString();
                            sb.Append("=\"").Append(WebUtility.HtmlEncode(aVal)).Append('"');
                        }
                    }
                    sb.Append('>');

                    if (VoidTags.Contains(tagName)) return;

                    if (tagName.Equals("style", StringComparison.OrdinalIgnoreCase))
                    {
                        int sc = doc.GetFirstChildId(nodeId);
                        while (sc >= 0)
                        {
                            if (doc.GetKind(sc) == CompactNodeKind.Text)
                            {
                                string css = doc.GetRawTextSpan(sc).ToString();
                                css = FontFaceRegex().Replace(css, match =>
                                {
                                    string fam = ExtractFamilyFromFontFace(match.Value);
                                    return !string.IsNullOrEmpty(fam) &&
                                           fontsByFamily.TryGetValue(fam, out var f) &&
                                           f.Classification.HasRemappedCmap
                                        ? "/* replaced remapped @font-face */"
                                        : match.Value;
                                });
                                sb.Append(css);
                            }
                            sc = doc.GetNextSiblingId(sc);
                        }
                    }
                    else
                    {
                        int child = doc.GetFirstChildId(nodeId);
                        while (child >= 0)
                        {
                            Walk(child);
                            child = doc.GetNextSiblingId(child);
                        }
                    }

                    sb.Append("</").Append(tagName).Append('>');
                    break;
                }

                case CompactNodeKind.Text:
                    if (rewrittenTexts.TryGetValue(nodeId, out string? replacement))
                    {
                        sb.Append(WebUtility.HtmlEncode(replacement));
                    }
                    else
                    {
                        sb.Append(doc.GetRawTextSpan(nodeId));
                    }
                    break;
            }
        }

        Walk(0);
        return sb.ToString();
    }

    private static string NormalizeFontName(string raw) =>
        raw.Trim().Trim('\'', '"').Trim();

    private sealed record HtmlFontEntry(string Family, FontClassificationResult Classification);
    private sealed record CssSimpleRule(string Selector, string Body, bool IsHiddenRule);

    [GeneratedRegex(@"@font-face\s*\{[^}]*\}", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex FontFaceRegex();

    [GeneratedRegex(@"font-family\s*:\s*([^;\}]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FontFamilyPropRegex();

    [GeneratedRegex(@"url\(\s*([^)]+)\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrlRegex();

    [GeneratedRegex(@"([^{}@]+)\{([^}]*)\}", RegexOptions.Singleline)]
    private static partial Regex CssRuleRegex();

    [GeneratedRegex(
        @"(?:display\s*:\s*none|visibility\s*:\s*hidden|opacity\s*:\s*0(?:\.0+)?(?:\s*;|\s*$)|font-size\s*:\s*0+(?:\.0+)?(?:px|pt|em|rem|%)?|clip\s*:\s*rect\(\s*0|clip-path\s*:\s*inset\(\s*(?:100|50)%|left\s*:\s*-\d{4,}px|top\s*:\s*-\d{4,}px)",
        RegexOptions.IgnoreCase)]
    private static partial Regex HiddenCssRegex();

    [GeneratedRegex(@"[ \t\r\n]+")]
    private static partial Regex WhitespaceCollapseRegex();
}
