namespace Glacier.Pdf.Mcp;

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Pdf.Documents;
using Glacier.Pdf.Markdown;
using Glacier.Scrape.Sanitization;

/// <summary>
/// Zero-dependency, Native AOT-compatible Model Context Protocol (MCP) server over stdio.
/// Exposes pure-C# document-to-Markdown conversion, forensic inspection, and text sanitization tools.
/// </summary>
public sealed class PdfMcpServer : IDisposable
{
    private const string ProtocolVersion = "2024-11-05";
    private static readonly string ServerVersion = ResolveServerVersion();

    private readonly TextReader _reader;
    private readonly TextWriter _writer;
    private readonly bool _ownsIo;
    private readonly string _allowedBaseDirectory;
    private readonly bool _allowAnyPath;
    private readonly bool _debugLoggingEnabled;
    private volatile bool _disposed;

    public string AllowedBaseDirectory => _allowedBaseDirectory;
    public bool AllowAnyPath => _allowAnyPath;

    public PdfMcpServer(string? allowedBaseDirectory = null, bool allowAnyPath = false)
        : this(
            new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true),
            CreateUtf8NoBomWriter(Console.OpenStandardOutput()),
            allowedBaseDirectory,
            allowAnyPath,
            ownsIo: true)
    {
    }

    public PdfMcpServer(Stream input, Stream output, string? allowedBaseDirectory = null, bool allowAnyPath = false)
        : this(
            new StreamReader(input ?? throw new ArgumentNullException(nameof(input)), Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true),
            CreateUtf8NoBomWriter(output ?? throw new ArgumentNullException(nameof(output))),
            allowedBaseDirectory,
            allowAnyPath,
            ownsIo: true)
    {
    }

    public PdfMcpServer(TextReader reader, TextWriter writer, string? allowedBaseDirectory = null, bool allowAnyPath = false)
        : this(reader ?? throw new ArgumentNullException(nameof(reader)), writer ?? throw new ArgumentNullException(nameof(writer)), allowedBaseDirectory, allowAnyPath, ownsIo: false)
    {
    }

    private PdfMcpServer(TextReader reader, TextWriter writer, string? allowedBaseDirectory, bool allowAnyPath, bool ownsIo)
    {
        _reader = reader;
        _writer = writer;
        _ownsIo = ownsIo;
        _allowAnyPath = allowAnyPath;

        string? envDir = Environment.GetEnvironmentVariable("GLACIER_PDF_ALLOWED_DIR");
        string resolved = !string.IsNullOrWhiteSpace(allowedBaseDirectory)
            ? allowedBaseDirectory
            : (!string.IsNullOrWhiteSpace(envDir) ? envDir : Directory.GetCurrentDirectory());
        _allowedBaseDirectory = Path.GetFullPath(resolved);

        string? debugEnv = Environment.GetEnvironmentVariable("GLACIER_PDF_MCP_DEBUG");
        _debugLoggingEnabled = string.Equals(debugEnv, "1", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(debugEnv, "true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        while (await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonElement? requestId = null;
            try
            {
                Log($"Received: {line}");
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;

                if (root.TryGetProperty("id", out JsonElement idElem) && idElem.ValueKind != JsonValueKind.Undefined)
                {
                    requestId = idElem.Clone();
                }

                if (!root.TryGetProperty("method", out JsonElement methodElem) || methodElem.ValueKind != JsonValueKind.String)
                {
                    if (HasNonNullId(requestId))
                    {
                        await SendErrorAsync(requestId, -32600, "Invalid Request: missing 'method' property.").ConfigureAwait(false);
                    }
                    continue;
                }

                string method = methodElem.GetString() ?? string.Empty;
                switch (method)
                {
                    case "initialize":
                        await SendInitializeResponseAsync(requestId).ConfigureAwait(false);
                        break;

                    case "notifications/initialized":
                    case "notifications/cancelled":
                        break;

                    case "ping":
                        await SendEmptyResultAsync(requestId).ConfigureAwait(false);
                        break;

                    case "tools/list":
                        await SendToolsListResponseAsync(requestId).ConfigureAwait(false);
                        break;

                    case "tools/call":
                        if (root.TryGetProperty("params", out JsonElement parameters) && parameters.ValueKind == JsonValueKind.Object)
                        {
                            try
                            {
                                string toolText = ExecuteToolCall(parameters);
                                await SendToolResultAsync(requestId, toolText, isError: false).ConfigureAwait(false);
                            }
                            catch (Exception toolEx)
                            {
                                Log($"Tool error: {toolEx.Message}");
                                await SendToolResultAsync(requestId, toolEx.Message, isError: true).ConfigureAwait(false);
                            }
                        }
                        else if (HasNonNullId(requestId))
                        {
                            await SendErrorAsync(requestId, -32602, "Missing parameters for tools/call.").ConfigureAwait(false);
                        }
                        break;

                    default:
                        if (HasNonNullId(requestId))
                        {
                            await SendErrorAsync(requestId, -32601, $"Method '{method}' not found.").ConfigureAwait(false);
                        }
                        break;
                }
            }
            catch (JsonException)
            {
                await SendErrorAsync(requestId, -32700, "Parse error.").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"Internal error: {ex.Message}");
                if (HasNonNullId(requestId))
                {
                    await SendErrorAsync(requestId, -32603, "Internal server error.").ConfigureAwait(false);
                }
            }
        }
    }

    internal string ResolveAllowedPath(string inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
            throw new ArgumentException("Argument 'path' must not be empty.");

        string combined = Path.IsPathRooted(inputPath)
            ? inputPath
            : Path.Combine(_allowedBaseDirectory, inputPath);
        string fullPath = Path.GetFullPath(combined);

        if (!_allowAnyPath)
        {
            string baseNormalized = NormalizeRootPath(_allowedBaseDirectory);
            string baseWithSep = baseNormalized.EndsWith(Path.DirectorySeparatorChar)
                ? baseNormalized
                : baseNormalized + Path.DirectorySeparatorChar;

            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            bool inside = string.Equals(fullPath, baseNormalized, cmp) ||
                          fullPath.StartsWith(baseWithSep, cmp);
            if (!inside)
            {
                throw new UnauthorizedAccessException($"Path '{inputPath}' escapes allowed directory '{_allowedBaseDirectory}'.");
            }

            RejectSymlinkEscape(fullPath, baseNormalized, baseWithSep, cmp);
        }

        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"File not found: {fullPath}");

        return fullPath;
    }

    private static void RejectSymlinkEscape(string fullPath, string baseNormalized, string baseWithSep, StringComparison cmp)
    {
        string? current = fullPath;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current))
            {
                var fi = new FileInfo(current);
                if (fi.LinkTarget is not null)
                {
                    FileSystemInfo? resolved = fi.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved is not null)
                    {
                        string targetFull = Path.GetFullPath(resolved.FullName);
                        if (!string.Equals(targetFull, baseNormalized, cmp) &&
                            !targetFull.StartsWith(baseWithSep, cmp))
                        {
                            throw new UnauthorizedAccessException($"Symlink target '{targetFull}' escapes allowed directory '{baseNormalized}'.");
                        }
                    }
                }
            }
            else if (Directory.Exists(current))
            {
                var di = new DirectoryInfo(current);
                if (di.LinkTarget is not null)
                {
                    FileSystemInfo? resolved = di.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved is not null)
                    {
                        string targetFull = Path.GetFullPath(resolved.FullName);
                        if (!string.Equals(targetFull, baseNormalized, cmp) &&
                            !targetFull.StartsWith(baseWithSep, cmp))
                        {
                            throw new UnauthorizedAccessException($"Directory symlink target '{targetFull}' escapes allowed directory '{baseNormalized}'.");
                        }
                    }
                }
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, cmp))
                break;
            if (string.Equals(NormalizeRootPath(current), baseNormalized, cmp))
                break;
            current = parent;
        }
    }

    private string ExecuteToolCall(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("name", out JsonElement nameElem) || nameElem.ValueKind != JsonValueKind.String)
            throw new ArgumentException("Missing tool 'name' in tools/call.");

        string toolName = nameElem.GetString() ?? string.Empty;
        JsonElement args = parameters.TryGetProperty("arguments", out JsonElement argsElem) && argsElem.ValueKind == JsonValueKind.Object
            ? argsElem
            : default;

        return toolName switch
        {
            "convert_to_markdown" => ToolConvertToMarkdown(args),
            "inspect_document" => ToolInspectDocument(args),
            "sanitize_text" => ToolSanitizeText(args),
            "ping" => ToolPing(),
            _ => throw new ArgumentException($"Unknown tool '{toolName}'."),
        };
    }

    private string ToolConvertToMarkdown(JsonElement args)
    {
        string rawPath = RequireString(args, "path");
        string fullPath = ResolveAllowedPath(rawPath);

        int? startPage = GetOptionalInt(args, "start_page");
        int? endPage = GetOptionalInt(args, "end_page");
        bool includeFrontmatter = GetOptionalBool(args, "include_frontmatter", defaultValue: true);
        int? maxChars = GetOptionalInt(args, "max_chars");
        bool forceVisual = GetOptionalBool(args, "force_visual", defaultValue: false);
        bool keepHidden = GetOptionalBool(args, "keep_hidden", defaultValue: false);
        bool omitNotices = GetOptionalBool(args, "omit_policy_notices", defaultValue: false);

        DocumentMarkdownResult result = DocumentMarkdownConverter.ConvertFile(
            fullPath,
            new DocumentMarkdownOptions
            {
                StartPage = startPage,
                EndPage = endPage,
                IncludeFrontmatter = includeFrontmatter,
                MaxCharacters = maxChars,
                ExtractionOptions = new DocumentExtractionOptions
                {
                    ForceVisualRecovery = forceVisual,
                    RemoveHiddenText = !keepHidden,
                    PreservePolicyNotices = !omitNotices,
                },
            });

        return result.Markdown;
    }

    private string ToolInspectDocument(JsonElement args)
    {
        string rawPath = RequireString(args, "path");
        string fullPath = ResolveAllowedPath(rawPath);
        bool forceVisual = GetOptionalBool(args, "force_visual", defaultValue: false);

        DocumentMarkdownResult md = DocumentMarkdownConverter.ConvertFile(
            fullPath,
            new DocumentMarkdownOptions
            {
                IncludeFrontmatter = false,
                ExtractionOptions = new DocumentExtractionOptions
                {
                    ForceVisualRecovery = forceVisual,
                    RemoveHiddenText = true,
                    PreservePolicyNotices = true,
                },
            });

        DocumentExtractionResult? ext = md.Extraction;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteString("sourceKind", md.SourceKind);
            w.WriteNumber("pageCount", md.PageCount);
            w.WriteNumber("estimatedRawTokens", md.EstimatedRawTokens);
            w.WriteNumber("estimatedMarkdownTokens", md.EstimatedMarkdownTokens);
            w.WriteNumber("estimatedTokenSavingsPercent", md.EstimatedTokenSavingsPercent);
            w.WriteBoolean("hasRemappedFonts", ext?.HasRemappedFonts ?? false);
            w.WriteBoolean("policyNoticeDetected", ext?.PolicyNoticeDetected ?? false);

            w.WriteStartArray("pagesRequiringImageInput");
            foreach (int pageNum in md.PagesRequiringImageInput)
            {
                w.WriteNumberValue(pageNum);
            }
            w.WriteEndArray();

            w.WriteStartArray("fonts");
            if (ext is not null)
            {
                foreach (FontIntegrityReport f in ext.Fonts)
                {
                    w.WriteStartObject();
                    w.WriteString("name", f.Name);
                    w.WriteString("familyName", f.FamilyName);
                    w.WriteBoolean("hasRemappedCmap", f.HasRemappedCmap);
                    w.WriteBoolean("isMonospaced", f.IsMonospaced);
                    w.WriteNumber("mappedGlyphCount", f.MappedGlyphCount);
                    w.WriteNumber("classifiedGlyphCount", f.ClassifiedGlyphCount);
                    w.WriteNumber("meanConfidence", f.MeanConfidence);
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();

            w.WriteStartArray("findings");
            if (ext is not null)
            {
                foreach (SanitizationFinding s in ext.Findings)
                {
                    w.WriteStartObject();
                    w.WriteString("category", s.Category.ToString());
                    w.WriteString("description", s.Description);
                    w.WriteString("preview", s.Preview);
                    w.WriteBoolean("removed", s.Removed);
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();

            w.WriteStartArray("warnings");
            if (ext is not null)
            {
                foreach (string warning in ext.Warnings)
                    w.WriteStringValue(warning);
            }
            w.WriteEndArray();

            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private string ToolSanitizeText(JsonElement args)
    {
        bool omitNotices = GetOptionalBool(args, "omit_policy_notices", defaultValue: false);
        string? text = GetOptionalString(args, "text");
        string? path = GetOptionalString(args, "path");

        if (text is null && path is null)
            throw new ArgumentException("Provide either 'text' or 'path' for sanitize_text.");

        string raw = text ?? File.ReadAllText(ResolveAllowedPath(path!), Encoding.UTF8);
        TextSanitizationResult res = TextSanitizer.Sanitize(
            raw,
            new TextSanitizationOptions
            {
                RemoveStealthUnicode = true,
                DetectPolicyNotices = true,
                PreservePolicyNotices = !omitNotices,
            });

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteBoolean("policyNoticeDetected", res.PolicyNoticeDetected);
            w.WriteString("sanitizedText", res.SanitizedText);
            w.WriteStartArray("findings");
            foreach (SanitizationFinding s in res.Findings)
            {
                w.WriteStartObject();
                w.WriteString("category", s.Category.ToString());
                w.WriteString("description", s.Description);
                w.WriteString("preview", s.Preview);
                w.WriteBoolean("removed", s.Removed);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private string ToolPing()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteString("status", "ok");
            w.WriteString("server", "Glacier.Pdf");
            w.WriteString("version", ServerVersion);
            w.WriteString("allowedBaseDirectory", _allowedBaseDirectory);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private Task SendInitializeResponseAsync(JsonElement? requestId)
    {
        return WriteJsonRpcAsync(w =>
        {
            WriteEnvelopeStart(w, requestId);
            w.WriteStartObject("result");
            w.WriteString("protocolVersion", ProtocolVersion);
            w.WriteStartObject("capabilities");
            w.WriteStartObject("tools");
            w.WriteBoolean("listChanged", false);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteStartObject("serverInfo");
            w.WriteString("name", "Glacier.Pdf");
            w.WriteString("version", ServerVersion);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        });
    }

    private Task SendToolsListResponseAsync(JsonElement? requestId)
    {
        return WriteJsonRpcAsync(w =>
        {
            WriteEnvelopeStart(w, requestId);
            w.WriteStartObject("result");
            w.WriteStartArray("tools");

            WriteToolDef(w, "convert_to_markdown",
                "Convert a local PDF, HTML, CSV, TSV, JSON, XML, or text file into sanitized Markdown with optional token-saving YAML frontmatter and page slicing.",
                static p =>
                {
                    WriteProp(p, "path", "string", "Path to the document relative to allowed directory (or absolute path inside it).");
                    WriteProp(p, "start_page", "integer", "Optional 1-based inclusive start page (PDF only).");
                    WriteProp(p, "end_page", "integer", "Optional 1-based inclusive end page (PDF only).");
                    WriteProp(p, "include_frontmatter", "boolean", "Prepend YAML metadata and estimated token savings (default true).");
                    WriteProp(p, "max_chars", "integer", "Optional maximum character budget before clean truncation.");
                    WriteProp(p, "force_visual", "boolean", "Force visual glyph recovery on all embedded fonts.");
                    WriteProp(p, "keep_hidden", "boolean", "Retain hidden PDF/HTML text traps instead of stripping them.");
                    WriteProp(p, "omit_policy_notices", "boolean", "Omit detected copyright/AI policy notices.");
                },
                ["path"]);

            WriteToolDef(w, "inspect_document",
                "Return compact JSON diagnostics for a local document (format, page count, estimated token savings, remapped fonts, sanitization findings) without dumping full text.",
                static p =>
                {
                    WriteProp(p, "path", "string", "Path to the document relative to allowed directory (or absolute path inside it).");
                    WriteProp(p, "force_visual", "boolean", "Force visual glyph recovery on all embedded fonts.");
                },
                ["path"]);

            WriteToolDef(w, "sanitize_text",
                "Strip zero-width/bidi/stealth Unicode characters and detect copyright or AI policy notices in text or a local file.",
                static p =>
                {
                    WriteProp(p, "text", "string", "Raw text to sanitize.");
                    WriteProp(p, "path", "string", "Alternative path to a local text/HTML file.");
                    WriteProp(p, "omit_policy_notices", "boolean", "Omit detected copyright/AI policy notices.");
                },
                []);

            WriteToolDef(w, "ping",
                "Check server health, version, and allowed base directory.",
                static _ => { },
                []);

            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        });
    }

    private Task SendEmptyResultAsync(JsonElement? requestId)
    {
        return WriteJsonRpcAsync(w =>
        {
            WriteEnvelopeStart(w, requestId);
            w.WriteStartObject("result");
            w.WriteEndObject();
            w.WriteEndObject();
        });
    }

    private Task SendToolResultAsync(JsonElement? requestId, string text, bool isError)
    {
        return WriteJsonRpcAsync(w =>
        {
            WriteEnvelopeStart(w, requestId);
            w.WriteStartObject("result");
            w.WriteStartArray("content");
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", text);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteBoolean("isError", isError);
            w.WriteEndObject();
            w.WriteEndObject();
        });
    }

    private Task SendErrorAsync(JsonElement? requestId, int code, string message)
    {
        return WriteJsonRpcAsync(w =>
        {
            WriteEnvelopeStart(w, requestId);
            w.WriteStartObject("error");
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            w.WriteEndObject();
            w.WriteEndObject();
        });
    }

    private async Task WriteJsonRpcAsync(Action<Utf8JsonWriter> writeAction)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            writeAction(w);
        }
        string line = Encoding.UTF8.GetString(ms.ToArray());
        await _writer.WriteLineAsync(line).ConfigureAwait(false);
        await _writer.FlushAsync().ConfigureAwait(false);
    }

    private static void WriteEnvelopeStart(Utf8JsonWriter w, JsonElement? requestId)
    {
        w.WriteStartObject();
        w.WriteString("jsonrpc", "2.0");
        w.WritePropertyName("id");
        if (requestId.HasValue)
            requestId.Value.WriteTo(w);
        else
            w.WriteNullValue();
    }

    private static void WriteToolDef(
        Utf8JsonWriter w,
        string name,
        string description,
        Action<Utf8JsonWriter> writeProperties,
        string[] required)
    {
        w.WriteStartObject();
        w.WriteString("name", name);
        w.WriteString("description", description);
        w.WriteStartObject("inputSchema");
        w.WriteString("type", "object");
        w.WriteStartObject("properties");
        writeProperties(w);
        w.WriteEndObject();
        if (required.Length > 0)
        {
            w.WriteStartArray("required");
            foreach (string r in required) w.WriteStringValue(r);
            w.WriteEndArray();
        }
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void WriteProp(Utf8JsonWriter w, string name, string type, string description)
    {
        w.WriteStartObject(name);
        w.WriteString("type", type);
        w.WriteString("description", description);
        w.WriteEndObject();
    }

    private static string RequireString(JsonElement args, string property)
    {
        string? val = GetOptionalString(args, property);
        if (string.IsNullOrWhiteSpace(val))
            throw new ArgumentException($"Missing required string argument '{property}'.");
        return val;
    }

    private static string? GetOptionalString(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object) return null;
        if (!args.TryGetProperty(property, out JsonElement elem)) return null;
        return elem.ValueKind == JsonValueKind.String ? elem.GetString() : null;
    }

    private static int? GetOptionalInt(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object) return null;
        if (!args.TryGetProperty(property, out JsonElement elem)) return null;
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out int v)) return v;
        return null;
    }

    private static bool GetOptionalBool(JsonElement args, string property, bool defaultValue)
    {
        if (args.ValueKind != JsonValueKind.Object) return defaultValue;
        if (!args.TryGetProperty(property, out JsonElement elem)) return defaultValue;
        if (elem.ValueKind == JsonValueKind.True) return true;
        if (elem.ValueKind == JsonValueKind.False) return false;
        return defaultValue;
    }

    private static bool HasNonNullId(JsonElement? requestId) =>
        requestId.HasValue && requestId.Value.ValueKind != JsonValueKind.Null;

    private static string NormalizeRootPath(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (root is not null && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string ResolveServerVersion()
    {
        Version? v = typeof(PdfMcpServer).Assembly.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.0.1";
    }

    private static StreamWriter CreateUtf8NoBomWriter(Stream output) =>
        new(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };

    private void Log(string message)
    {
        if (!_debugLoggingEnabled) return;
        try { Console.Error.WriteLine($"[Glacier.Pdf.MCP {DateTime.UtcNow:O}] {message}"); }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsIo)
        {
            _reader.Dispose();
            _writer.Dispose();
        }
    }
}
