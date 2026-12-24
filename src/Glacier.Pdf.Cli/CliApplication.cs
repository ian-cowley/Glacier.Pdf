namespace Glacier.Pdf.Cli;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Glacier.Pdf.Documents;
using Glacier.Pdf.Markdown;
using Glacier.Pdf.Mcp;
using Glacier.Pdf.Recognition;
using Glacier.Scrape.Sanitization;

/// <summary>
/// Command-line runner for <c>glacier-pdf</c> (<c>extract</c>, <c>markdown</c>, <c>inspect</c>, <c>sanitize</c>, <c>mcp</c>).
/// Uses <see cref="Utf8JsonWriter"/> exclusively for zero-reflection Native AOT compatibility.
/// </summary>
public static class CliApplication
{
    public static int Run(string[] args, TextWriter? stdout = null, TextWriter? stderr = null, TextReader? stdin = null)
    {
        TextWriter outWriter = stdout ?? Console.Out;
        TextWriter errWriter = stderr ?? Console.Error;

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(outWriter);
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args.Skip(1).ToArray();

        try
        {
            return command switch
            {
                "extract" => RunExtract(rest, outWriter, errWriter),
                "markdown" or "md" => RunMarkdown(rest, outWriter, errWriter),
                "inspect" => RunInspect(rest, outWriter, errWriter),
                "sanitize" => RunSanitize(rest, outWriter, errWriter),
                "mcp" => RunMcp(rest, outWriter, errWriter, stdin),
                _ => UnknownCommand(command, errWriter),
            };
        }
        catch (Exception ex)
        {
            errWriter.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static int RunExtract(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? inputPath = null;
        string? outputPath = null;
        string? reportPath = null;
        string? refFontPath = null;
        string? fontPath = null;
        string? textLiteral = null;
        string? textFilePath = null;
        string format = "text";
        bool forceVisual = false;
        bool keepHidden = false;
        bool omitNotices = false;
        bool verbose = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "-h":
                case "--help":
                    PrintUsage(stdout);
                    return 0;
                case "-o":
                case "--output":
                    outputPath = RequireArg(args, ref i, a);
                    break;
                case "--format":
                    format = RequireArg(args, ref i, a).ToLowerInvariant();
                    break;
                case "--report":
                    reportPath = RequireArg(args, ref i, a);
                    break;
                case "--ref-font":
                    refFontPath = RequireArg(args, ref i, a);
                    break;
                case "--font":
                    fontPath = RequireArg(args, ref i, a);
                    break;
                case "--text":
                    textLiteral = RequireArg(args, ref i, a);
                    break;
                case "--text-file":
                    textFilePath = RequireArg(args, ref i, a);
                    break;
                case "--force-visual":
                    forceVisual = true;
                    break;
                case "--keep-hidden":
                    keepHidden = true;
                    break;
                case "--omit-policy-notices":
                    omitNotices = true;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                default:
                    if (a.StartsWith('-'))
                    {
                        throw new ArgumentException($"Unknown option '{a}'.");
                    }
                    inputPath ??= a;
                    break;
            }
        }

        byte[]? refFontBytes = refFontPath is not null ? File.ReadAllBytes(refFontPath) : null;
        var options = new DocumentExtractionOptions
        {
            ReferenceFontBytes = refFontBytes,
            ForceVisualRecovery = forceVisual,
            RemoveHiddenText = !keepHidden,
            PreservePolicyNotices = !omitNotices,
        };

        DocumentExtractionResult result;
        if (fontPath is not null)
        {
            byte[] fontBytes = File.ReadAllBytes(fontPath);
            string encodedInput = textLiteral
                ?? (textFilePath is not null ? File.ReadAllText(textFilePath, Encoding.UTF8)
                : inputPath is not null ? File.ReadAllText(inputPath, Encoding.UTF8)
                : throw new ArgumentException("Provide --text, --text-file, or an input file alongside --font."));

            result = FontGlyphAnalyzer.RecoverText(fontBytes, encodedInput, options);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(inputPath))
            {
                throw new ArgumentException("Missing input file path (or --font ...).");
            }
            if (!File.Exists(inputPath))
            {
                throw new FileNotFoundException($"Input file not found: {inputPath}");
            }

            string ext = Path.GetExtension(inputPath).ToLowerInvariant();
            result = ext switch
            {
                ".pdf" => PdfTextExtractor.ExtractFile(inputPath, options),
                ".html" or ".htm" or ".xhtml" => HtmlDocumentTextExtractor.ExtractFile(inputPath, options),
                _ => throw new ArgumentException($"Unsupported input extension '{ext}'. Use .pdf, .html, or pass --font <font>."),
            };
        }

        if (verbose)
        {
            stderr.WriteLine($"[{result.SourceKind}] Fonts={result.Fonts.Count}, HasRemapped={result.HasRemappedFonts}, PolicyNotice={result.PolicyNoticeDetected}, Findings={result.Findings.Count}");
            foreach (var f in result.Fonts)
            {
                stderr.WriteLine($"  Font '{f.Name}' ({f.FamilyName}): Remapped={f.HasRemappedCmap}, Monospace={f.IsMonospaced}, PUA={f.PuaGlyphRatio:P1}, Mismatch={f.VisualMismatchRatio:P1}, InconsistentPost={f.InconsistentPostNameCount}, MeanConf={f.MeanConfidence:P1}");
            }
            foreach (var s in result.Findings)
            {
                stderr.WriteLine($"  Finding [{s.Category}] (removed={s.Removed}): {s.Description}");
            }
            foreach (var w in result.Warnings)
            {
                stderr.WriteLine($"  Warning: {w}");
            }
        }

        if (reportPath is not null)
        {
            File.WriteAllText(reportPath, SerializeExtractionResultJson(result), Encoding.UTF8);
        }

        string payload = format switch
        {
            "text" => result.ExtractedText,
            "html" => result.SanitizedHtml ?? result.ExtractedText,
            "json" => SerializeExtractionResultJson(result),
            "markdown" or "md" => fontPath is null && inputPath is not null
                ? DocumentMarkdownConverter.ConvertFile(inputPath, new DocumentMarkdownOptions
                {
                    ExtractionOptions = options,
                }).Markdown
                : result.ExtractedText,
            _ => throw new ArgumentException($"Invalid --format '{format}'. Expected text, html, markdown, or json."),
        };

        if (outputPath is not null)
        {
            File.WriteAllText(outputPath, payload, Encoding.UTF8);
            stderr.WriteLine($"Wrote {format} output to {outputPath}");
        }
        else
        {
            stdout.WriteLine(payload);
        }

        return 0;
    }

    private static int RunInspect(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? inputPath = null;
        string? refFontPath = null;
        string? glyphSheetPath = null;
        bool asJson = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "-h":
                case "--help":
                    PrintUsage(stdout);
                    return 0;
                case "--ref-font":
                    refFontPath = RequireArg(args, ref i, a);
                    break;
                case "--glyph-sheet":
                    glyphSheetPath = RequireArg(args, ref i, a);
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    if (a.StartsWith('-')) throw new ArgumentException($"Unknown option '{a}'.");
                    inputPath ??= a;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            throw new FileNotFoundException($"Input file not found: {inputPath}");
        }

        var options = new DocumentExtractionOptions
        {
            ReferenceFontBytes = refFontPath is not null ? File.ReadAllBytes(refFontPath) : null,
        };

        string ext = Path.GetExtension(inputPath).ToLowerInvariant();
        if (ext is ".ttf" or ".otf" or ".woff" or ".woff2")
        {
            byte[] fontBytes = File.ReadAllBytes(inputPath);
            var (cls, report) = FontGlyphAnalyzer.InspectFont(fontBytes, options);

            if (glyphSheetPath is not null)
            {
                byte[] png = GlyphSheetRenderer.RenderContactSheetPng(fontBytes, cls);
                File.WriteAllBytes(glyphSheetPath, png);
                stderr.WriteLine($"Wrote glyph sheet PNG to {glyphSheetPath}");
            }

            if (asJson)
            {
                stdout.WriteLine(SerializeFontInspectionJson(report, cls));
            }
            else
            {
                stdout.WriteLine($"Font: {report.FamilyName} | Monospaced={report.IsMonospaced} | Remapped={report.HasRemappedCmap}");
                stdout.WriteLine($"Mapped={report.MappedGlyphCount} | PUA={report.PuaGlyphRatio:P1} | Mismatch={report.VisualMismatchRatio:P1} | InconsistentPost={report.InconsistentPostNameCount} | MeanConf={report.MeanConfidence:P1}");
                stdout.WriteLine("GID\tDeclared\tPostName\tRecovered\tConf\tAlts");
                foreach (var p in cls.Predictions.Values.OrderBy(static p => p.GlyphId))
                {
                    string decl = p.DeclaredCodePoint is int cp ? $"U+{cp:X4}" : "-";
                    string post = string.IsNullOrEmpty(p.DeclaredPostName) ? "-" : (p.HasInconsistentPostName ? $"{p.DeclaredPostName}!" : p.DeclaredPostName);
                    string alts = string.Join(", ", p.TopCandidates.Skip(1).Take(2).Select(static a => $"{a.Character}({a.Score:0.00})"));
                    stdout.WriteLine($"{p.GlyphId}\t{decl}\t{post}\t{p.BestCharacter}\t{p.Confidence:0.00}\t{alts}");
                }
            }
            return 0;
        }

        DocumentExtractionResult docResult = ext switch
        {
            ".pdf" => PdfTextExtractor.ExtractFile(inputPath, options),
            ".html" or ".htm" => HtmlDocumentTextExtractor.ExtractFile(inputPath, options),
            _ => throw new ArgumentException($"Unsupported inspect input '{ext}'."),
        };

        if (asJson)
        {
            stdout.WriteLine(SerializeExtractionResultJson(docResult));
        }
        else
        {
            stdout.WriteLine($"Source={docResult.SourceKind} | HasRemapped={docResult.HasRemappedFonts} | PolicyNotice={docResult.PolicyNoticeDetected} | Fonts={docResult.Fonts.Count} | Findings={docResult.Findings.Count}");
            foreach (var f in docResult.Fonts)
            {
                stdout.WriteLine($"  Font '{f.Name}' ({f.FamilyName}): Remapped={f.HasRemappedCmap}, PUA={f.PuaGlyphRatio:P1}, Mismatch={f.VisualMismatchRatio:P1}, InconsistentPost={f.InconsistentPostNameCount}, MeanConf={f.MeanConfidence:P1}");
            }
            foreach (var s in docResult.Findings)
            {
                stdout.WriteLine($"  Finding [{s.Category}] (removed={s.Removed}): {s.Description} | {s.Preview}");
            }
        }
        return 0;
    }

    private static int RunSanitize(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? inputPath = null;
        string? outputPath = null;
        bool omitNotices = false;
        bool asJson = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "-h":
                case "--help":
                    PrintUsage(stdout);
                    return 0;
                case "-o":
                case "--output":
                    outputPath = RequireArg(args, ref i, a);
                    break;
                case "--omit-policy-notices":
                    omitNotices = true;
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    if (a.StartsWith('-')) throw new ArgumentException($"Unknown option '{a}'.");
                    inputPath ??= a;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            throw new FileNotFoundException($"Input file not found: {inputPath}");
        }

        string raw = File.ReadAllText(inputPath, Encoding.UTF8);
        TextSanitizationResult res = TextSanitizer.Sanitize(
            raw,
            new TextSanitizationOptions
            {
                RemoveStealthUnicode = true,
                DetectPolicyNotices = true,
                PreservePolicyNotices = !omitNotices,
            });

        string payload = asJson ? SerializeSanitizationResultJson(res) : res.SanitizedText;
        if (outputPath is not null)
        {
            File.WriteAllText(outputPath, payload, Encoding.UTF8);
            stderr.WriteLine($"Wrote sanitized output to {outputPath}");
        }
        else
        {
            stdout.WriteLine(payload);
        }

        return 0;
    }

    private static string SerializeExtractionResultJson(DocumentExtractionResult result)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("sourceKind", result.SourceKind);
            w.WriteBoolean("hasRemappedFonts", result.HasRemappedFonts);
            w.WriteBoolean("policyNoticeDetected", result.PolicyNoticeDetected);
            w.WriteString("extractedText", result.ExtractedText);
            if (result.SanitizedHtml is not null)
            {
                w.WriteString("sanitizedHtml", result.SanitizedHtml);
            }

            w.WriteStartArray("fonts");
            foreach (FontIntegrityReport f in result.Fonts)
            {
                WriteFontReport(w, f);
            }
            w.WriteEndArray();

            w.WriteStartArray("findings");
            foreach (SanitizationFinding finding in result.Findings)
            {
                WriteFinding(w, finding);
            }
            w.WriteEndArray();

            w.WriteStartArray("warnings");
            foreach (string warning in result.Warnings)
            {
                w.WriteStringValue(warning);
            }
            w.WriteEndArray();

            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeFontInspectionJson(FontIntegrityReport report, FontClassificationResult cls)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WritePropertyName("report");
            WriteFontReport(w, report);

            w.WriteStartArray("predictions");
            foreach (GlyphPrediction p in cls.Predictions.Values.OrderBy(static g => g.GlyphId))
            {
                w.WriteStartObject();
                w.WriteNumber("glyphId", p.GlyphId);
                if (p.DeclaredCodePoint is int cp)
                {
                    w.WriteString("declaredCodePoint", $"U+{cp:X4}");
                }
                else
                {
                    w.WriteNull("declaredCodePoint");
                }
                w.WriteString("declaredPostName", p.DeclaredPostName);
                w.WriteBoolean("hasInconsistentPostName", p.HasInconsistentPostName);
                w.WriteString("bestCharacter", p.BestCharacter);
                w.WriteNumber("confidence", p.Confidence);

                w.WriteStartArray("alternatives");
                foreach (GlyphCandidate alt in p.TopCandidates.Take(3))
                {
                    w.WriteStartObject();
                    w.WriteString("character", alt.Character);
                    w.WriteNumber("score", alt.Score);
                    w.WriteString("matchedFont", alt.MatchedFont);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeSanitizationResultJson(TextSanitizationResult res)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteBoolean("policyNoticeDetected", res.PolicyNoticeDetected);
            w.WriteString("sanitizedText", res.SanitizedText);
            w.WriteStartArray("findings");
            foreach (SanitizationFinding finding in res.Findings)
            {
                WriteFinding(w, finding);
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteFontReport(Utf8JsonWriter w, FontIntegrityReport f)
    {
        w.WriteStartObject();
        w.WriteString("name", f.Name);
        w.WriteString("familyName", f.FamilyName);
        w.WriteBoolean("hasRemappedCmap", f.HasRemappedCmap);
        w.WriteBoolean("isMonospaced", f.IsMonospaced);
        w.WriteNumber("mappedGlyphCount", f.MappedGlyphCount);
        w.WriteNumber("classifiedGlyphCount", f.ClassifiedGlyphCount);
        w.WriteNumber("puaGlyphRatio", f.PuaGlyphRatio);
        w.WriteNumber("visualMismatchRatio", f.VisualMismatchRatio);
        w.WriteNumber("inconsistentPostNameCount", f.InconsistentPostNameCount);
        w.WriteNumber("meanConfidence", f.MeanConfidence);
        w.WriteEndObject();
    }

    private static void WriteFinding(Utf8JsonWriter w, SanitizationFinding s)
    {
        w.WriteStartObject();
        w.WriteString("category", s.Category.ToString());
        w.WriteString("description", s.Description);
        w.WriteString("preview", s.Preview);
        w.WriteBoolean("removed", s.Removed);
        w.WriteEndObject();
    }

    private static int RunMarkdown(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? inputPath = null;
        string? outputPath = null;
        string? pagesSpec = null;
        string? refFontPath = null;
        int? maxChars = null;
        bool includeFrontmatter = true;
        bool includePageHeaders = true;
        bool forceVisual = false;
        bool keepHidden = false;
        bool omitNotices = false;
        bool asJson = false;
        bool verbose = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "-h":
                case "--help":
                    PrintUsage(stdout);
                    return 0;
                case "-o":
                case "--output":
                    outputPath = RequireArg(args, ref i, a);
                    break;
                case "--pages":
                    pagesSpec = RequireArg(args, ref i, a);
                    break;
                case "--ref-font":
                    refFontPath = RequireArg(args, ref i, a);
                    break;
                case "--max-chars":
                    string rawMax = RequireArg(args, ref i, a);
                    if (!int.TryParse(rawMax, out int parsedMax) || parsedMax < 1)
                        throw new ArgumentException($"Invalid --max-chars '{rawMax}'. Expected positive integer.");
                    maxChars = parsedMax;
                    break;
                case "--no-frontmatter":
                    includeFrontmatter = false;
                    break;
                case "--no-page-headers":
                    includePageHeaders = false;
                    break;
                case "--force-visual":
                    forceVisual = true;
                    break;
                case "--keep-hidden":
                    keepHidden = true;
                    break;
                case "--omit-policy-notices":
                    omitNotices = true;
                    break;
                case "--json":
                    asJson = true;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                default:
                    if (a.StartsWith('-'))
                        throw new ArgumentException($"Unknown option '{a}'.");
                    inputPath ??= a;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath))
            throw new ArgumentException("Missing input file path for markdown command.");
        if (!File.Exists(inputPath))
            throw new FileNotFoundException($"Input file not found: {inputPath}");

        var (startPage, endPage) = ParsePagesSpec(pagesSpec);
        byte[]? refFontBytes = refFontPath is not null ? File.ReadAllBytes(refFontPath) : null;

        DocumentMarkdownResult md = DocumentMarkdownConverter.ConvertFile(
            inputPath,
            new DocumentMarkdownOptions
            {
                StartPage = startPage,
                EndPage = endPage,
                IncludeFrontmatter = includeFrontmatter,
                IncludePageHeaders = includePageHeaders,
                MaxCharacters = maxChars,
                ExtractionOptions = new DocumentExtractionOptions
                {
                    ReferenceFontBytes = refFontBytes,
                    ForceVisualRecovery = forceVisual,
                    RemoveHiddenText = !keepHidden,
                    PreservePolicyNotices = !omitNotices,
                },
            });

        if (verbose)
        {
            stderr.WriteLine(
                $"[{md.SourceKind}] Pages={md.IncludedPageCount}/{md.PageCount}, EstRawTokens={md.EstimatedRawTokens}, EstMdTokens={md.EstimatedMarkdownTokens}, Savings={md.EstimatedTokenSavingsPercent:0.0}%, Truncated={md.Truncated}");
            if (md.Extraction is not null)
            {
                foreach (string w in md.Extraction.Warnings)
                    stderr.WriteLine($"  Warning: {w}");
            }
        }

        string payload = asJson ? SerializeMarkdownResultJson(md) : md.Markdown;
        if (outputPath is not null)
        {
            File.WriteAllText(outputPath, payload, Encoding.UTF8);
            stderr.WriteLine($"Wrote Markdown output to {outputPath}");
        }
        else
        {
            stdout.WriteLine(payload);
        }

        return 0;
    }

    private static int RunMcp(string[] args, TextWriter stdout, TextWriter stderr, TextReader? stdin)
    {
        string? allowedDir = null;
        bool allowAnyPath = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "-h":
                case "--help":
                    PrintUsage(stdout);
                    return 0;
                case "--allowed-dir":
                    allowedDir = RequireArg(args, ref i, a);
                    break;
                case "--allow-any-path":
                    allowAnyPath = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{a}' for mcp command.");
            }
        }

        using var server = stdin is not null
            ? new PdfMcpServer(stdin, stdout, allowedDir, allowAnyPath)
            : new PdfMcpServer(allowedDir, allowAnyPath);

        stderr.WriteLine($"Glacier.Pdf MCP Server started (allowedDir={server.AllowedBaseDirectory}, allowAnyPath={server.AllowAnyPath}).");
        server.RunAsync().GetAwaiter().GetResult();
        return 0;
    }

    private static (int? StartPage, int? EndPage) ParsePagesSpec(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return (null, null);

        string trimmed = spec.Trim();
        int dash = trimmed.IndexOf('-');
        if (dash < 0)
        {
            if (!int.TryParse(trimmed, out int single) || single < 1)
                throw new ArgumentException($"Invalid --pages value '{spec}'. Expected N or N-M (1-based).");
            return (single, single);
        }

        string left = trimmed[..dash].Trim();
        string right = trimmed[(dash + 1)..].Trim();
        if (!int.TryParse(left, out int start) || start < 1 ||
            !int.TryParse(right, out int end) || end < start)
        {
            throw new ArgumentException($"Invalid --pages range '{spec}'. Expected N-M with 1 <= N <= M.");
        }
        return (start, end);
    }

    private static string SerializeMarkdownResultJson(DocumentMarkdownResult md)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("sourceKind", md.SourceKind);
            w.WriteNumber("pageCount", md.PageCount);
            w.WriteNumber("includedPageCount", md.IncludedPageCount);
            w.WriteBoolean("truncated", md.Truncated);
            w.WriteNumber("estimatedRawTokens", md.EstimatedRawTokens);
            w.WriteNumber("estimatedMarkdownTokens", md.EstimatedMarkdownTokens);
            w.WriteNumber("estimatedTokenSavingsPercent", md.EstimatedTokenSavingsPercent);
            w.WriteBoolean("hasRemappedFonts", md.Extraction?.HasRemappedFonts ?? false);
            w.WriteBoolean("policyNoticeDetected", md.Extraction?.PolicyNoticeDetected ?? false);
            w.WriteString("markdown", md.Markdown);
            w.WriteStartArray("warnings");
            if (md.Extraction is not null)
            {
                foreach (string warning in md.Extraction.Warnings)
                    w.WriteStringValue(warning);
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static int UnknownCommand(string cmd, TextWriter stderr)
    {
        stderr.WriteLine($"Unknown command '{cmd}'. Run --help for usage.");
        return 1;
    }

    private static string RequireArg(string[] args, ref int index, string flag)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"Missing value after '{flag}'.");
        }
        return args[++index];
    }

    private static void PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine("""
glacier-pdf - Pure C# .NET 10 PDF/HTML Text Extractor, Markdown Converter & MCP Server

Usage:
  glacier-pdf extract <input.pdf|input.html> [options]
  glacier-pdf extract --font <font.ttf|otf|woff|woff2> (--text <str> | --text-file <file>) [options]
  glacier-pdf markdown <file> [-o <out.md>] [--pages <N|N-M>] [--no-frontmatter] [--no-page-headers] [--max-chars <N>] [--json] [--verbose]
  glacier-pdf inspect <file.pdf|file.html|font> [--ref-font <font>] [--glyph-sheet <out.png>] [--json]
  glacier-pdf sanitize <file.txt|file.html> [-o <out>] [--omit-policy-notices] [--json]
  glacier-pdf mcp [--allowed-dir <dir>] [--allow-any-path]

Options:
  -o, --output <path>        Write recovered output to file instead of stdout
  --format <text|html|md|json> Output format for extract (default: text)
  --pages <N|N-M>            1-based page or page range to convert (PDF only)
  --no-frontmatter           Omit YAML metadata header from markdown output
  --no-page-headers          Omit ## Page N separators in multi-page PDFs
  --max-chars <N>            Truncate markdown output cleanly at character budget
  --report <path>            Write full forensic JSON diagnostics report
  --ref-font <path>          Provide a reference font for Stage 0 outline matching
  --force-visual             Run visual glyph classification on all embedded fonts
  --keep-hidden              Retain hidden/invisible PDF or HTML elements
  --omit-policy-notices      Omit detected AI/copyright policy notices instead of preserving them
  --allowed-dir <dir>        Restrict MCP server file access to this directory
  --allow-any-path           Disable MCP directory containment (explicit opt-in)
  --verbose                  Print font integrity and sanitization findings to stderr
""");
    }
}
