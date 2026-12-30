namespace Glacier.Pdf.Documents;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Glacier.Graphics.Text;
using Glacier.Pdf.Fonts;
using Glacier.Pdf.Recognition;
using Glacier.Scrape.Sanitization;

/// <summary>
/// Extracts readable text from PDF documents, filters hidden text-operator artifacts,
/// detects corrupt <c>/ToUnicode</c> mappings, and recovers text visually via <see cref="GlyphClassifier"/>.
/// </summary>
public static class PdfTextExtractor
{
    public static DocumentExtractionResult ExtractFile(string pdfPath, DocumentExtractionOptions? options = null)
    {
        byte[] bytes = File.ReadAllBytes(pdfPath);
        return ExtractBytes(bytes, options);
    }

    public static DocumentExtractionResult ExtractBytes(byte[] pdfBytes, DocumentExtractionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(pdfBytes);
        options ??= new DocumentExtractionOptions();
        var (bank, ownsBank) = options.ResolveBank();
        try
        {
            return ExtractBytesCore(pdfBytes, options, bank);
        }
        finally
        {
            if (ownsBank) bank.Dispose();
        }
    }

    private static DocumentExtractionResult ExtractBytesCore(
        byte[] pdfBytes,
        DocumentExtractionOptions options,
        ReferenceFontBank bank)
    {
        PdfDocumentParser doc = PdfDocumentParser.Open(pdfBytes);

        var result = new DocumentExtractionResult
        {
            ExtractedText = string.Empty,
            SourceKind = "PDF",
        };

        PdfDict? catalog = doc.ResolveDict(doc.Trailer.GetOrDefault("Root"));
        PdfObject? pagesObj = catalog?.GetOrDefault("Pages");
        int? pagesRootObjId = pagesObj is PdfRef pagesRef ? pagesRef.ObjectNumber : null;
        PdfDict? pagesRoot = catalog is not null ? doc.ResolveDict(pagesObj) : null;
        if (pagesRoot is null)
        {
            result.Warnings.Add("PDF catalog/Pages root could not be resolved.");
            return result;
        }

        var pageNodes = new List<(PdfDict pageDict, PdfDict? inheritedResources)>();
        var visitedPageObjIds = new HashSet<int>();
        var visitedPageDicts = new HashSet<PdfDict>(ReferenceEqualityComparer.Instance);
        CollectPages(doc, pagesRoot, pagesRootObjId, inheritedResources: null, pageNodes, visitedPageObjIds, visitedPageDicts, depth: 0, result.Warnings);

        var fontCache = new FontCache();
        var runs = new List<PdfTextRun>();
        var pageMediaStats = new PageMediaStats[pageNodes.Count];

        for (int p = 0; p < pageNodes.Count; p++)
        {
            if (p > 0)
            {
                runs.Add(PdfTextRun.PageBreak(p + 1));
            }

            var (pageDict, inheritedRes) = pageNodes[p];
            PdfDict? resources = MergeResources(doc, inheritedRes, doc.ResolveDict(pageDict.GetOrDefault("Resources")));
            byte[] contentBytes = ReadPageContents(doc, pageDict);

            var stats = new PageMediaStats();
            pageMediaStats[p] = stats;

            var interpreter = new PageContentInterpreter(doc, resources, fontCache, runs, result.Warnings, pageNumber: p + 1, mediaStats: stats);
            interpreter.Execute(contentBytes);
        }

        var usedGidsByFont = new Dictionary<int, HashSet<ushort>>();
        foreach (PdfTextRun run in runs)
        {
            if (run.IsBreak || run.Font is null) continue;
            if (!usedGidsByFont.TryGetValue(run.Font.UniqueKey, out var set))
            {
                set = [];
                usedGidsByFont[run.Font.UniqueKey] = set;
            }
            foreach (uint code in DecodeCodes(run.RawBytes, run.Font))
            {
                if (run.Font.TryResolveGlyphId(code, out ushort gid) && gid != 0)
                {
                    set.Add(gid);
                }
            }
        }

        foreach (PdfFontInfo fontInfo in fontCache.Values)
        {
            if (fontInfo.EmbeddedFontBytes is { Length: > 0 } fontBytes)
            {
                try
                {
                    usedGidsByFont.TryGetValue(fontInfo.UniqueKey, out var extraGids);
                    fontInfo.Classification = GlyphClassifier.ClassifyFont(fontBytes, bank, extraGids);

                    FontClassificationResult cls = fontInfo.Classification;
                    EvaluateToUnicodeIntegrity(fontInfo, cls);
                    int nonBlank = cls.Predictions.Values.Count(static p => !p.IsBlank);
                    double meanConf = nonBlank > 0
                        ? cls.Predictions.Values.Where(static p => !p.IsBlank).Average(static p => p.Confidence)
                        : 1.0;

                    result.Fonts.Add(new FontIntegrityReport(
                        fontInfo.BaseFontName,
                        cls.ParsedFont.FamilyName,
                        cls.HasRemappedCmap,
                        cls.Calibration.IsMonospaced,
                        cls.ParsedFont.CodePointToGlyphId.Count,
                        cls.Predictions.Count,
                        cls.PuaRatio,
                        cls.MismatchRatio,
                        cls.InconsistentPostNameCount,
                        meanConf));
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"Could not classify embedded font '{fontInfo.BaseFontName}': {ex.Message}");
                }
            }
            else
            {
                result.Fonts.Add(new FontIntegrityReport(
                    fontInfo.BaseFontName,
                    fontInfo.BaseFontName,
                    HasRemappedCmap: false,
                    IsMonospaced: false,
                    MappedGlyphCount: fontInfo.ToUnicode.Count,
                    ClassifiedGlyphCount: 0,
                    PuaGlyphRatio: 0,
                    VisualMismatchRatio: 0,
                    InconsistentPostNameCount: 0,
                    MeanConfidence: 1.0));
            }
        }

        foreach (PdfFontInfo fontInfo in fontCache.Values)
        {
            if (fontInfo.Classification is null) continue;
            if (!fontInfo.Classification.HasRemappedCmap && !options.ForceVisualRecovery) continue;

            var tokenStream = new List<DocumentGlyphToken>();
            foreach (PdfTextRun run in runs)
            {
                if (run.IsBreak)
                {
                    tokenStream.Add(new DocumentGlyphToken(null, run.LiteralBreak));
                    continue;
                }
                if (run.IsHidden && options.RemoveHiddenText) continue;
                if (!ReferenceEquals(run.Font, fontInfo)) continue;

                foreach (uint code in DecodeCodes(run.RawBytes, fontInfo))
                {
                    if (fontInfo.TryResolveGlyphId(code, out ushort gid))
                    {
                        tokenStream.Add(new DocumentGlyphToken(gid, string.Empty));
                    }
                }
            }

            ContextualGlyphRefiner.Refine(tokenStream, fontInfo.Classification.Predictions);
        }

        var sb = new StringBuilder();
        var pageLineBuilders = new Dictionary<int, List<ExtractedTextLine>>();
        var pageTextBuilders = new Dictionary<int, StringBuilder>();
        var currentLineSb = new StringBuilder();
        int currentPage = 1;
        double lineWeightedSize = 0;
        int lineVisibleChars = 0;
        int lineBoldChars = 0;
        int lineMonoChars = 0;

        void FlushCurrentLine(int pageNum)
        {
            if (currentLineSb.Length == 0) return;
            string rawLine = currentLineSb.ToString();
            currentLineSb.Clear();

            string trimmedLine = TextSanitizer.Sanitize(
                rawLine,
                new TextSanitizationOptions
                {
                    RemoveStealthUnicode = true,
                    DetectPolicyNotices = false,
                    PreservePolicyNotices = options.PreservePolicyNotices,
                }).SanitizedText.Trim();

            if (trimmedLine.Length > 0)
            {
                double domSize = lineVisibleChars > 0 ? lineWeightedSize / lineVisibleChars : 12.0;
                bool isBold = lineVisibleChars > 0 && lineBoldChars * 2 >= lineVisibleChars;
                bool isMono = lineVisibleChars > 0 && lineMonoChars * 2 >= lineVisibleChars;
                if (!pageLineBuilders.TryGetValue(pageNum, out var linesList))
                {
                    linesList = [];
                    pageLineBuilders[pageNum] = linesList;
                }
                linesList.Add(new ExtractedTextLine(trimmedLine, domSize, isBold, isMono));
            }

            lineWeightedSize = 0;
            lineVisibleChars = 0;
            lineBoldChars = 0;
            lineMonoChars = 0;
        }

        StringBuilder GetPageTextBuilder(int pageNum)
        {
            if (!pageTextBuilders.TryGetValue(pageNum, out var psb))
            {
                psb = new StringBuilder();
                pageTextBuilders[pageNum] = psb;
            }
            return psb;
        }

        foreach (PdfTextRun run in runs)
        {
            if (run.IsBreak)
            {
                sb.Append(run.LiteralBreak);
                if (run.IsPageBreak)
                {
                    FlushCurrentLine(currentPage);
                    currentPage = run.PageNumber;
                }
                else if (run.LiteralBreak.Contains('\n'))
                {
                    FlushCurrentLine(currentPage);
                    GetPageTextBuilder(currentPage).Append(run.LiteralBreak);
                }
                else
                {
                    currentLineSb.Append(run.LiteralBreak);
                    GetPageTextBuilder(currentPage).Append(run.LiteralBreak);
                }
                continue;
            }

            string decoded = DecodeRunText(run, options.ForceVisualRecovery);
            if (run.IsHidden)
            {
                string preview = decoded.Trim();
                if (preview.Length > 120) preview = preview[..117] + "...";
                if (!string.IsNullOrEmpty(preview))
                {
                    result.Findings.Add(new SanitizationFinding(
                        run.HiddenCategory,
                        run.HiddenReason,
                        preview,
                        Removed: options.RemoveHiddenText));
                }

                if (options.RemoveHiddenText)
                {
                    continue;
                }
            }

            sb.Append(decoded);
            if (decoded.Length > 0)
            {
                currentPage = run.PageNumber;
                GetPageTextBuilder(currentPage).Append(decoded);
                currentLineSb.Append(decoded);
                int charLen = decoded.Length;
                bool isMono = run.IsMonospace || run.Font?.Classification?.Calibration.IsMonospaced == true;
                lineWeightedSize += run.FontSize * charLen;
                lineVisibleChars += charLen;
                if (run.IsBold) lineBoldChars += charLen;
                if (isMono) lineMonoChars += charLen;
            }
        }
        FlushCurrentLine(currentPage);

        var pageSanitizeOpts = new TextSanitizationOptions
        {
            RemoveStealthUnicode = true,
            DetectPolicyNotices = false,
            PreservePolicyNotices = options.PreservePolicyNotices,
        };
        for (int p = 1; p <= pageNodes.Count; p++)
        {
            string rawPageText = pageTextBuilders.TryGetValue(p, out var psb) ? psb.ToString() : string.Empty;
            string cleanPageText = TextSanitizer.Sanitize(rawPageText, pageSanitizeOpts).SanitizedText;
            List<ExtractedTextLine> pageLines = pageLineBuilders.TryGetValue(p, out var pl) ? pl : [];
            PageMediaStats stats = pageMediaStats[p - 1];
            int visibleChars = cleanPageText.Count(static c => !char.IsWhiteSpace(c));
            (bool needsImage, string? reason) = ClassifyPageImageRequirement(stats.ImageObjectCount, stats.VectorGraphicOpCount, visibleChars);
            result.Pages.Add(new ExtractedDocumentPage(p, cleanPageText, pageLines)
            {
                ImageObjectCount = stats.ImageObjectCount,
                VectorGraphicOpCount = stats.VectorGraphicOpCount,
                RequiresImageInput = needsImage,
                ImageInputReason = reason,
            });
        }

        TextSanitizationResult sanitized = TextSanitizer.Sanitize(
            sb.ToString(),
            new TextSanitizationOptions
            {
                RemoveStealthUnicode = true,
                DetectPolicyNotices = true,
                PreservePolicyNotices = options.PreservePolicyNotices,
            });

        result.Findings.AddRange(sanitized.Findings);

        return new DocumentExtractionResult
        {
            ExtractedText = sanitized.SanitizedText,
            SourceKind = result.SourceKind,
            PolicyNoticeDetected = sanitized.PolicyNoticeDetected,
        }.WithCopiedDiagnosticsFrom(result);
    }

    private static string DecodeRunText(PdfTextRun run, bool forceVisualRecovery)
    {
        if (run.Font is null) return string.Empty;
        PdfFontInfo font = run.Font;
        bool useVisual = font.Classification is not null && (font.Classification.HasRemappedCmap || forceVisualRecovery);

        var sb = new StringBuilder();
        foreach (uint code in DecodeCodes(run.RawBytes, font))
        {
            if (useVisual && font.TryResolveGlyphId(code, out ushort gid))
            {
                string ch = font.Classification!.GetResolvedText(gid);
                if (!string.IsNullOrEmpty(ch))
                {
                    sb.Append(ch);
                    continue;
                }
            }

            if (font.ToUnicode.TryGetValue(code, out string? mapped))
            {
                sb.Append(mapped);
            }
            else if (font.SimpleEncodingMap.TryGetValue((byte)code, out char encChar))
            {
                sb.Append(encChar);
            }
            else if (code is >= 0x20 and <= 0xFF)
            {
                sb.Append((char)code);
            }
        }

        return sb.ToString();
    }

    private static IEnumerable<uint> DecodeCodes(byte[] raw, PdfFontInfo font)
    {
        if (font.IsType0)
        {
            for (int i = 0; i + 1 < raw.Length; i += 2)
            {
                yield return (uint)((raw[i] << 8) | raw[i + 1]);
            }
        }
        else
        {
            foreach (byte b in raw)
            {
                yield return b;
            }
        }
    }

    private static void EvaluateToUnicodeIntegrity(PdfFontInfo fontInfo, FontClassificationResult cls)
    {
        if (fontInfo.IsType0 && fontInfo.ToUnicode.Count == 0 && cls.Predictions.Count > 0)
        {
            cls.HasRemappedCmap = true;
            return;
        }

        int checkedCount = 0;
        int mismatchCount = 0;
        foreach (var (code, tuText) in fontInfo.ToUnicode)
        {
            if (!fontInfo.TryResolveGlyphId(code, out ushort gid) ||
                !cls.Predictions.TryGetValue(gid, out var pred) ||
                pred.IsBlank ||
                string.IsNullOrEmpty(pred.BestCharacter))
            {
                continue;
            }

            checkedCount++;
            bool hasPua = tuText.EnumerateRunes().Any(static r => GlyphClassifier.IsPrivateUseCodePoint(r.Value));
            if (hasPua || tuText.Length > 2 || !string.Equals(tuText, pred.BestCharacter, StringComparison.Ordinal))
            {
                mismatchCount++;
            }
        }

        if (checkedCount > 0)
        {
            double ratio = (double)mismatchCount / checkedCount;
            cls.MismatchRatio = Math.Max(cls.MismatchRatio, ratio);
            if (ratio >= 0.25)
            {
                cls.HasRemappedCmap = true;
            }
        }
    }

    private static void CollectPages(
        PdfDocumentParser doc,
        PdfDict node,
        int? nodeObjId,
        PdfDict? inheritedResources,
        List<(PdfDict page, PdfDict? inheritedResources)> output,
        HashSet<int> visitedPageObjIds,
        HashSet<PdfDict> visitedPageDicts,
        int depth,
        List<string> warnings)
    {
        if (depth > PdfLimits.MaxNestingDepth)
        {
            warnings.Add($"PDF /Pages tree exceeded maximum nesting depth ({PdfLimits.MaxNestingDepth}).");
            return;
        }
        if (output.Count >= PdfLimits.MaxPages)
        {
            warnings.Add($"PDF exceeded maximum page limit ({PdfLimits.MaxPages}).");
            return;
        }
        if (nodeObjId is int objId && !visitedPageObjIds.Add(objId))
        {
            warnings.Add($"Skipped cyclic or duplicate /Pages object {objId}.");
            return;
        }
        if (!visitedPageDicts.Add(node))
        {
            warnings.Add("Skipped cyclic or duplicate /Pages dictionary node.");
            return;
        }

        string? type = doc.ResolveName(node.GetOrDefault("Type"));
        PdfDict? res = MergeResources(doc, inheritedResources, doc.ResolveDict(node.GetOrDefault("Resources")));

        if (type == "Page" || (!node.Entries.ContainsKey("Kids") && node.Entries.ContainsKey("Contents")))
        {
            output.Add((node, res));
            return;
        }

        if (doc.ResolveArray(node.GetOrDefault("Kids")) is PdfArray kids)
        {
            foreach (PdfObject kidRef in kids.Items)
            {
                if (output.Count >= PdfLimits.MaxPages)
                {
                    warnings.Add($"PDF exceeded maximum page limit ({PdfLimits.MaxPages}).");
                    return;
                }
                int? kidObjId = kidRef is PdfRef kr ? kr.ObjectNumber : null;
                if (doc.ResolveDict(kidRef) is PdfDict kidDict)
                {
                    CollectPages(doc, kidDict, kidObjId, res, output, visitedPageObjIds, visitedPageDicts, depth + 1, warnings);
                }
            }
        }
    }

    private static PdfDict? MergeResources(PdfDocumentParser doc, PdfDict? parent, PdfDict? child)
    {
        if (parent is null) return child;
        if (child is null) return parent;

        var merged = new Dictionary<string, PdfObject>(parent.Entries, StringComparer.Ordinal);
        foreach (var (key, val) in child.Entries)
        {
            if (merged.TryGetValue(key, out var existing) &&
                doc.ResolveDict(existing) is PdfDict parentSub &&
                doc.ResolveDict(val) is PdfDict childSub)
            {
                var subMerged = new Dictionary<string, PdfObject>(parentSub.Entries, StringComparer.Ordinal);
                foreach (var skv in childSub.Entries) subMerged[skv.Key] = skv.Value;
                merged[key] = new PdfDict(subMerged);
            }
            else
            {
                merged[key] = val;
            }
        }
        return new PdfDict(merged);
    }

    private static byte[] ReadPageContents(PdfDocumentParser doc, PdfDict pageDict)
    {
        PdfObject contents = pageDict.GetOrDefault("Contents") ?? PdfNull.Instance;
        PdfObject resolved = doc.Resolve(contents);

        if (resolved is PdfStream singleStream)
        {
            return doc.DecodeStream(singleStream);
        }

        if (resolved is PdfArray arr)
        {
            using var ms = new MemoryStream();
            foreach (PdfObject item in arr.Items)
            {
                if (doc.ResolveStream(item) is PdfStream stm)
                {
                    byte[] chunk = doc.DecodeStream(stm);
                    ms.Write(chunk);
                    ms.WriteByte((byte)'\n');
                }
            }
            return ms.ToArray();
        }

        return [];
    }

    private sealed class FontCache
    {
        private readonly Dictionary<int, PdfFontInfo> _byObjNum = [];
        private readonly Dictionary<PdfDict, PdfFontInfo> _byInlineDict = new(ReferenceEqualityComparer.Instance);
        private int _nextInlineKey = -1;

        public IEnumerable<PdfFontInfo> Values => _byObjNum.Values.Concat(_byInlineDict.Values);

        public bool TryGetIndirect(int objNum, out PdfFontInfo? info) => _byObjNum.TryGetValue(objNum, out info);
        public void SetIndirect(int objNum, PdfFontInfo info) => _byObjNum[objNum] = info;

        public bool TryGetInline(PdfDict dict, out PdfFontInfo? info) => _byInlineDict.TryGetValue(dict, out info);
        public int AllocateInlineKey() => _nextInlineKey--;
        public void SetInline(PdfDict dict, PdfFontInfo info) => _byInlineDict[dict] = info;
    }

    private sealed class FormBudget
    {
        public int Invocations;
        public bool LimitWarned;
    }

    private sealed class PageMediaStats
    {
        public int ImageObjectCount;
        public int VectorGraphicOpCount;
    }

    private static (bool RequiresImage, string? Reason) ClassifyPageImageRequirement(
        int imageCount,
        int vectorOpCount,
        int visibleChars)
    {
        if (imageCount > 0 && visibleChars < 80)
        {
            return (true, "scanned_or_image_only_page");
        }

        if (imageCount >= 2 && visibleChars < 400)
        {
            return (true, "image_heavy_page");
        }

        if (vectorOpCount >= 12)
        {
            return (true, "chart_or_vector_heavy_page");
        }

        return (false, null);
    }

    private sealed class PageContentInterpreter(
        PdfDocumentParser doc,
        PdfDict? resources,
        FontCache fontCache,
        List<PdfTextRun> runs,
        List<string> warnings,
        HashSet<PdfStream>? activeForms = null,
        FormBudget? formBudget = null,
        int formDepth = 0,
        GraphicsState? initialState = null,
        int pageNumber = 1,
        PageMediaStats? mediaStats = null)
    {
        private readonly Stack<GraphicsState> _stateStack = new();
        private readonly HashSet<PdfStream> _activeForms = activeForms ?? new HashSet<PdfStream>(ReferenceEqualityComparer.Instance);
        private readonly FormBudget _formBudget = formBudget ?? new FormBudget();
        private GraphicsState _state = initialState is not null ? initialState with { } : new();
        private bool _inText;
        private double _tmX, _tmY, _lineStartX, _lineStartY;
        private double _lastTextEndX, _lastTextY;
        private bool _hasLastText;

        public void Execute(byte[] contentBytes)
        {
            var tokens = PdfDocumentParser.TokenizeContentStream(contentBytes);
            var operands = new List<PdfObject>(8);

            foreach (PdfObject tok in tokens)
            {
                if (tok is not PdfOperator op)
                {
                    operands.Add(tok);
                    continue;
                }

                HandleOperator(op.Op, operands);
                operands.Clear();
            }
        }

        private void HandleOperator(string op, List<PdfObject> args)
        {
            switch (op)
            {
                case "q":
                    _stateStack.Push(_state with { });
                    break;
                case "Q":
                    if (_stateStack.Count > 0) _state = _stateStack.Pop();
                    break;
                case "cm":
                    if (args.Count >= 6 && args[0] is PdfNumber a && args[3] is PdfNumber d)
                    {
                        _state.CtmScale = Math.Max(Math.Abs(a.Value), Math.Abs(d.Value));
                    }
                    break;
                case "BT":
                    _inText = true;
                    _tmX = _tmY = _lineStartX = _lineStartY = 0;
                    _state.TextScale = 1.0;
                    break;
                case "ET":
                    _inText = false;
                    break;
                case "Tf":
                    if (args.Count >= 2 && args[0] is PdfName fontName && args[1] is PdfNumber sizeNum)
                    {
                        _state.FontSize = sizeNum.Value;
                        _state.CurrentFont = ResolveResourceFont(fontName.Name);
                    }
                    break;
                case "TL":
                    if (args.Count >= 1 && args[0] is PdfNumber tl) _state.Leading = tl.Value;
                    break;
                case "Tr":
                    if (args.Count >= 1 && args[0] is PdfNumber tr) _state.RenderMode = tr.AsInt;
                    break;
                case "g":
                    if (args.Count >= 1 && args[0] is PdfNumber g)
                    {
                        _state.IsWhiteFill = g.Value >= 0.99;
                    }
                    break;
                case "rg":
                    if (args.Count >= 3 && args[0] is PdfNumber r && args[1] is PdfNumber gr && args[2] is PdfNumber b)
                    {
                        _state.IsWhiteFill = r.Value >= 0.99 && gr.Value >= 0.99 && b.Value >= 0.99;
                    }
                    break;
                case "gs":
                    if (args.Count >= 1 && args[0] is PdfName gsName)
                    {
                        ApplyExtGState(gsName.Name);
                    }
                    break;
                case "Tm":
                    if (args.Count >= 6 &&
                        args[0] is PdfNumber ta && args[3] is PdfNumber td &&
                        args[4] is PdfNumber tx && args[5] is PdfNumber ty)
                    {
                        _state.TextScale = Math.Max(Math.Abs(ta.Value), Math.Abs(td.Value));
                        _tmX = _lineStartX = tx.Value;
                        _tmY = _lineStartY = ty.Value;
                        EmitLineBreakIfMoved();
                    }
                    break;
                case "Td":
                case "TD":
                    if (args.Count >= 2 && args[0] is PdfNumber dx && args[1] is PdfNumber dy)
                    {
                        if (op == "TD") _state.Leading = -dy.Value;
                        _lineStartX += dx.Value;
                        _lineStartY += dy.Value;
                        _tmX = _lineStartX;
                        _tmY = _lineStartY;
                        EmitLineBreakIfMoved();
                    }
                    break;
                case "T*":
                    _lineStartY -= _state.Leading;
                    _tmX = _lineStartX;
                    _tmY = _lineStartY;
                    EmitLineBreakIfMoved();
                    break;
                case "Tj":
                    if (_inText && args.Count >= 1 && args[0] is PdfBytes bytes)
                    {
                        EmitTextBytes(bytes.Bytes);
                    }
                    break;
                case "'":
                    _lineStartY -= _state.Leading;
                    _tmX = _lineStartX;
                    _tmY = _lineStartY;
                    EmitLineBreakIfMoved();
                    if (_inText && args.Count >= 1 && args[0] is PdfBytes sqBytes)
                    {
                        EmitTextBytes(sqBytes.Bytes);
                    }
                    break;
                case "\"":
                    if (_inText && args.Count >= 3 && args[2] is PdfBytes dqBytes)
                    {
                        _lineStartY -= _state.Leading;
                        _tmX = _lineStartX;
                        _tmY = _lineStartY;
                        EmitLineBreakIfMoved();
                        EmitTextBytes(dqBytes.Bytes);
                    }
                    break;
                case "TJ":
                    if (_inText && args.Count >= 1 && args[0] is PdfArray arr)
                    {
                        foreach (PdfObject item in arr.Items)
                        {
                            if (item is PdfBytes itemBytes)
                            {
                                EmitTextBytes(itemBytes.Bytes);
                            }
                            else if (item is PdfNumber kern && kern.Value < -180)
                            {
                                runs.Add(PdfTextRun.Space());
                            }
                        }
                    }
                    break;
                case "Do":
                    if (args.Count >= 1 && args[0] is PdfName xName)
                    {
                        ExecuteFormXObject(xName.Name);
                    }
                    break;
                case "BI":
                    if (mediaStats is not null) mediaStats.ImageObjectCount++;
                    break;
                case "S":
                case "s":
                case "f":
                case "F":
                case "f*":
                case "B":
                case "B*":
                case "b":
                case "b*":
                    if (mediaStats is not null) mediaStats.VectorGraphicOpCount++;
                    break;
            }
        }

        private void EmitLineBreakIfMoved()
        {
            if (!_hasLastText) return;
            double dy = Math.Abs(_tmY - _lastTextY);
            double fontH = Math.Max(4.0, Math.Abs(_state.FontSize * _state.TextScale));
            if (dy > fontH * 0.45)
            {
                runs.Add(dy > fontH * 1.65 ? PdfTextRun.ParagraphBreak() : PdfTextRun.LineBreak());
                _hasLastText = false;
            }
            else if (_tmX - _lastTextEndX > fontH * 0.25)
            {
                runs.Add(PdfTextRun.Space());
            }
        }

        private void EmitTextBytes(byte[] bytes)
        {
            if (bytes.Length == 0) return;

            double effSize = Math.Abs(_state.FontSize * _state.TextScale * _state.CtmScale);
            bool isHidden = _state.RenderMode == 3 || effSize < 1.0 || _state.FillAlpha <= 0.01 || _state.IsWhiteFill;
            SanitizationCategory category;
            string reason;

            if (_state.RenderMode == 3)
            {
                category = SanitizationCategory.InvisiblePdfText;
                reason = "Invisible text rendering mode (Tr 3)";
            }
            else if (effSize < 1.0)
            {
                category = SanitizationCategory.MicroFontText;
                reason = $"Sub-1pt font size ({effSize:0.##}pt)";
            }
            else if (_state.FillAlpha <= 0.01)
            {
                category = SanitizationCategory.TransparentText;
                reason = "Zero fill opacity (ca 0)";
            }
            else if (_state.IsWhiteFill)
            {
                category = SanitizationCategory.SameColorText;
                reason = "White-on-white fill color";
            }
            else
            {
                category = SanitizationCategory.InvisiblePdfText;
                reason = string.Empty;
            }

            runs.Add(new PdfTextRun(
                _state.CurrentFont,
                bytes,
                isHidden,
                category,
                reason,
                IsBreak: false,
                string.Empty,
                PageNumber: pageNumber,
                FontSize: effSize > 0 ? effSize : Math.Abs(_state.FontSize),
                IsBold: IsBoldFontName(_state.CurrentFont?.BaseFontName),
                IsMonospace: IsMonospaceFontName(_state.CurrentFont?.BaseFontName)));
            if (!isHidden)
            {
                _hasLastText = true;
                _lastTextY = _tmY;
                double charCount = _state.CurrentFont?.IsType0 == true ? bytes.Length / 2.0 : bytes.Length;
                _lastTextEndX = _tmX + charCount * Math.Abs(_state.FontSize) * 0.5;
                _tmX = _lastTextEndX;
            }
        }

        private void ApplyExtGState(string gsName)
        {
            if (resources is null) return;
            PdfDict? gsDict = doc.ResolveDict(resources.GetOrDefault("ExtGState"));
            PdfDict? entry = gsDict is not null ? doc.ResolveDict(gsDict.GetOrDefault(gsName)) : null;
            if (entry is null) return;
            if (entry.GetOrDefault("ca") is PdfNumber ca)
            {
                _state.FillAlpha = ca.Value;
            }
        }

        private void ExecuteFormXObject(string xName)
        {
            if (resources is null) return;
            PdfDict? xDict = doc.ResolveDict(resources.GetOrDefault("XObject"));
            if (xDict is null) return;
            if (doc.ResolveStream(xDict.GetOrDefault(xName)) is not PdfStream formStream) return;
            string? subtype = doc.ResolveName(formStream.Dict.GetOrDefault("Subtype"));
            if (subtype == "Image")
            {
                if (mediaStats is not null) mediaStats.ImageObjectCount++;
                return;
            }
            if (subtype != "Form") return;

            if (formDepth >= PdfLimits.MaxFormDepth)
            {
                warnings.Add($"Skipped /Form XObject '{xName}': exceeded maximum nesting depth ({PdfLimits.MaxFormDepth}).");
                return;
            }
            if (_formBudget.Invocations >= PdfLimits.MaxFormInvocations)
            {
                if (!_formBudget.LimitWarned)
                {
                    _formBudget.LimitWarned = true;
                    warnings.Add($"PDF page exceeded maximum /Form XObject invocations ({PdfLimits.MaxFormInvocations}).");
                }
                return;
            }
            if (!_activeForms.Add(formStream))
            {
                warnings.Add($"Skipped cyclic /Form XObject '{xName}'.");
                return;
            }

            try
            {
                _formBudget.Invocations++;
                PdfDict? formRes = MergeResources(doc, resources, doc.ResolveDict(formStream.Dict.GetOrDefault("Resources")));
                byte[] formBytes = doc.DecodeStream(formStream);
                var sub = new PageContentInterpreter(doc, formRes, fontCache, runs, warnings, _activeForms, _formBudget, formDepth + 1, _state, pageNumber, mediaStats);
                sub.Execute(formBytes);
            }
            finally
            {
                _activeForms.Remove(formStream);
            }
        }

        private PdfFontInfo? ResolveResourceFont(string fontResourceName)
        {
            if (resources is null) return null;
            PdfDict? fontTable = doc.ResolveDict(resources.GetOrDefault("Font"));
            if (fontTable is null) return null;
            if (!fontTable.TryGet(fontResourceName, out PdfObject fontRef)) return null;

            if (fontRef is PdfRef r)
            {
                if (fontCache.TryGetIndirect(r.ObjectNumber, out PdfFontInfo? existing))
                {
                    return existing;
                }

                PdfDict? fontDict = doc.ResolveDict(fontRef);
                if (fontDict is null) return null;

                PdfFontInfo info = BuildFontInfo(doc, r.ObjectNumber, fontDict);
                fontCache.SetIndirect(r.ObjectNumber, info);
                return info;
            }
            else
            {
                PdfDict? fontDict = doc.ResolveDict(fontRef);
                if (fontDict is null) return null;

                if (fontCache.TryGetInline(fontDict, out PdfFontInfo? existing))
                {
                    return existing;
                }

                PdfFontInfo info = BuildFontInfo(doc, fontCache.AllocateInlineKey(), fontDict);
                fontCache.SetInline(fontDict, info);
                return info;
            }
        }
    }

    private static PdfFontInfo BuildFontInfo(PdfDocumentParser doc, int uniqueKey, PdfDict fontDict)
    {
        string subtype = doc.ResolveName(fontDict.GetOrDefault("Subtype")) ?? string.Empty;
        string baseFont = doc.ResolveName(fontDict.GetOrDefault("BaseFont")) ?? $"Font_{uniqueKey}";
        bool isType0 = subtype == "Type0";

        var toUnicode = new Dictionary<uint, string>();
        if (doc.ResolveStream(fontDict.GetOrDefault("ToUnicode")) is PdfStream tuStream)
        {
            toUnicode = PdfDocumentParser.ParseToUnicodeCMap(doc.DecodeStream(tuStream));
        }

        PdfDict? descriptorDict = null;
        bool cidToGidIdentity = false;
        byte[]? cidToGidBytes = null;

        if (isType0)
        {
            if (doc.ResolveArray(fontDict.GetOrDefault("DescendantFonts")) is PdfArray descArr && descArr.Items.Count > 0)
            {
                PdfDict? descFont = doc.ResolveDict(descArr.Items[0]);
                if (descFont is not null)
                {
                    descriptorDict = doc.ResolveDict(descFont.GetOrDefault("FontDescriptor"));
                    PdfObject mapObj = doc.Resolve(descFont.GetOrDefault("CIDToGIDMap"));
                    if (mapObj is PdfName mapName && mapName.Name == "Identity")
                    {
                        cidToGidIdentity = true;
                    }
                    else if (mapObj is PdfStream mapStream)
                    {
                        cidToGidBytes = doc.DecodeStream(mapStream);
                    }
                    else
                    {
                        cidToGidIdentity = true;
                    }
                }
            }
        }
        else
        {
            descriptorDict = doc.ResolveDict(fontDict.GetOrDefault("FontDescriptor"));
        }

        byte[]? embeddedBytes = null;
        if (descriptorDict is not null)
        {
            foreach (string key in new[] { "FontFile2", "FontFile3", "FontFile" })
            {
                if (doc.ResolveStream(descriptorDict.GetOrDefault(key)) is PdfStream fontStream)
                {
                    try
                    {
                        embeddedBytes = WoffDecoder.NormalizeToSfnt(doc.DecodeStream(fontStream));
                        break;
                    }
                    catch
                    {
                        // Ignore unsupported font stream formats
                    }
                }
            }
        }

        ParsedFont? parsed = null;
        if (embeddedBytes is not null)
        {
            try
            {
                parsed = SfntFontParser.Parse(embeddedBytes);
            }
            catch
            {
                embeddedBytes = null;
            }
        }

        var simpleEnc = BuildSimpleEncodingMap(doc, fontDict);

        return new PdfFontInfo
        {
            UniqueKey = uniqueKey,
            BaseFontName = baseFont,
            IsType0 = isType0,
            IsCidToGidIdentity = cidToGidIdentity,
            CidToGidMapBytes = cidToGidBytes,
            EmbeddedFontBytes = embeddedBytes,
            ParsedFont = parsed,
            ToUnicode = toUnicode,
            SimpleEncodingMap = simpleEnc,
        };
    }

    private static Dictionary<byte, char> BuildSimpleEncodingMap(PdfDocumentParser doc, PdfDict fontDict)
    {
        var map = new Dictionary<byte, char>();
        for (int b = 0x20; b <= 0xFF; b++)
        {
            map[(byte)b] = (char)b;
        }

        PdfObject encObj = doc.Resolve(fontDict.GetOrDefault("Encoding"));
        if (encObj is PdfDict encDict && doc.ResolveArray(encDict.GetOrDefault("Differences")) is PdfArray diffs)
        {
            int curCode = 0;
            foreach (PdfObject item in diffs.Items)
            {
                if (item is PdfNumber num)
                {
                    curCode = num.AsInt;
                }
                else if (item is PdfName glyphName && curCode is >= 0 and <= 255)
                {
                    if (AdobeGlyphList.TryResolve(glyphName.Name, out string uni) && uni.Length > 0)
                    {
                        map[(byte)curCode] = uni[0];
                    }
                    curCode++;
                }
            }
        }

        return map;
    }

    private sealed class PdfFontInfo
    {
        public int UniqueKey { get; init; }
        public string BaseFontName { get; init; } = string.Empty;
        public bool IsType0 { get; init; }
        public bool IsCidToGidIdentity { get; init; }
        public byte[]? CidToGidMapBytes { get; init; }
        public byte[]? EmbeddedFontBytes { get; init; }
        public ParsedFont? ParsedFont { get; init; }
        public Dictionary<uint, string> ToUnicode { get; init; } = [];
        public Dictionary<byte, char> SimpleEncodingMap { get; init; } = [];
        public FontClassificationResult? Classification { get; set; }

        public bool TryResolveGlyphId(uint code, out ushort gid)
        {
            gid = 0;
            if (IsType0)
            {
                if (CidToGidMapBytes is not null)
                {
                    int off = (int)code * 2;
                    if (off + 2 <= CidToGidMapBytes.Length)
                    {
                        gid = BinaryPrimitives.ReadUInt16BigEndian(CidToGidMapBytes.AsSpan(off, 2));
                        return gid != 0 || code == 0;
                    }
                }

                if (IsCidToGidIdentity && code <= ushort.MaxValue)
                {
                    gid = (ushort)code;
                    return true;
                }
            }

            if (ParsedFont is not null)
            {
                if (ParsedFont.CodePointToGlyphId.TryGetValue((int)code, out gid))
                {
                    return true;
                }

                if (SimpleEncodingMap.TryGetValue((byte)code, out char ch) &&
                    ParsedFont.CodePointToGlyphId.TryGetValue(ch, out gid))
                {
                    return true;
                }

                if (code <= 0xFF && ParsedFont.CodePointToGlyphId.TryGetValue(0xF000 + (int)code, out gid))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static bool IsBoldFontName(string? fontName)
    {
        if (string.IsNullOrEmpty(fontName)) return false;
        return fontName.Contains("Bold", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Black", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Heavy", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Demi", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Semibold", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMonospaceFontName(string? fontName)
    {
        if (string.IsNullOrEmpty(fontName)) return false;
        return fontName.Contains("Courier", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Consolas", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Mono", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Menlo", StringComparison.OrdinalIgnoreCase) ||
               fontName.Contains("Fixed", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record PdfTextRun(
        PdfFontInfo? Font,
        byte[] RawBytes,
        bool IsHidden,
        SanitizationCategory HiddenCategory,
        string HiddenReason,
        bool IsBreak,
        string LiteralBreak,
        int PageNumber = 1,
        double FontSize = 12.0,
        bool IsBold = false,
        bool IsMonospace = false,
        bool IsPageBreak = false)
    {
        public static PdfTextRun Space() => new(null, [], false, SanitizationCategory.InvisiblePdfText, string.Empty, true, " ");
        public static PdfTextRun LineBreak() => new(null, [], false, SanitizationCategory.InvisiblePdfText, string.Empty, true, "\n");
        public static PdfTextRun ParagraphBreak() => new(null, [], false, SanitizationCategory.InvisiblePdfText, string.Empty, true, "\n\n");
        public static PdfTextRun PageBreak(int nextPage = 1) => new(null, [], false, SanitizationCategory.InvisiblePdfText, string.Empty, true, "\n\n", PageNumber: nextPage, IsPageBreak: true);
    }

    private sealed record GraphicsState
    {
        public PdfFontInfo? CurrentFont { get; set; }
        public double FontSize { get; set; } = 12.0;
        public double TextScale { get; set; } = 1.0;
        public double CtmScale { get; set; } = 1.0;
        public double Leading { get; set; } = 14.0;
        public int RenderMode { get; set; }
        public double FillAlpha { get; set; } = 1.0;
        public bool IsWhiteFill { get; set; }
    }
}
