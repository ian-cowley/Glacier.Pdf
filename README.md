![Glacier.Pdf Banner](assets/banner.jpg)

# Glacier.Pdf

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-0891b2.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier.Pdf` provides pure C# `.NET 10+` PDF reading, object-stream and content-stream parsing, corrupt-`/ToUnicode` visual glyph recovery, HTML `@font-face` extraction, and document-level sanitization in one Native AOT assembly.

Use [`Glacier.Graphics`](https://github.com/ian-cowley/Glacier.Graphics) (`Glacier.Graphics.Pdf`) when writing new vector PDF 1.7 documents, and use `Glacier.Pdf` when reading, inspecting, sanitizing, or visually recovering text from existing PDF and HTML files.

![Glacier.Pdf Overview](assets/overview.jpg)

## Quick Start

```powershell
dotnet restore Glacier.Pdf.slnx
dotnet build Glacier.Pdf.slnx --configuration Release --no-restore
```

Extract readable text, inspect font integrity, and audit hidden content in C#:

```csharp
using Glacier.Pdf.Documents;

DocumentExtractionResult pdfResult = PdfTextExtractor.ExtractFile("document.pdf");
Console.WriteLine($"HasRemappedFonts={pdfResult.HasRemappedFonts}, PolicyNotice={pdfResult.PolicyNoticeDetected}");
Console.WriteLine(pdfResult.ExtractedText);

DocumentExtractionResult htmlResult = HtmlDocumentTextExtractor.ExtractFile("article.html");
Console.WriteLine(htmlResult.ExtractedText);
```

Run the `glacier-pdf` Native AOT CLI from source:

```powershell
dotnet run --project src/Glacier.Pdf.Cli -- extract document.pdf --verbose
dotnet run --project src/Glacier.Pdf.Cli -- markdown document.pdf --pages 1-5 -o document.md
dotnet run --project src/Glacier.Pdf.Cli -- inspect obfuscated.woff2 --glyph-sheet sheet.png
dotnet run --project src/Glacier.Pdf.Cli -- sanitize page.html --json
dotnet run --project src/Glacier.Pdf.Cli -- mcp --allowed-dir C:\path\to\docs
```

Configure `glacier-pdf mcp` as a zero-Python stdio MCP server for Antigravity, Claude Code, or `Glacier.Agent`:

```json
{
  "mcpServers": {
    "glacier-pdf": {
      "command": "glacier-pdf",
      "args": ["mcp", "--allowed-dir", "/path/to/docs"]
    }
  }
}
```

## Key Capabilities

| Area | What It Covers | Mechanics |
| :--- | :--- | :--- |
| **Low-Level PDF Reader (`PdfDocumentParser`)** | XRef tables, PDF 1.5+ cross-reference streams, `/ObjStm`, `/FlateDecode` with PNG predictors, `/ASCIIHexDecode`, `/ASCII85Decode`, `/ToUnicode` | Pure managed span/buffer parser with zero native wrappers |
| **Visual Glyph Recovery (`GlyphClassifier`)** | Recovers text when `/ToUnicode` or font `cmap` mappings are missing, remapped, or PUA-obfuscated | `Glacier.Graphics` rasterization + `Glacier.Tensor` AVX-512 GEMM + `Glacier.Vector` SIMD NCC + `ContextualGlyphRefiner` |
| **HTML `@font-face` Extractor (`HtmlDocumentTextExtractor`)** | Inline data URIs, local `.ttf`/`.otf`/`.woff`/`.woff2` stylesheets, hidden DOM/CSS/event traps | Built on `Glacier.Scrape` (`CompactHtmlDocument`, `TextSanitizer`) and `WoffDecoder` |
| **Document Hygiene & Policy Audit** | Hidden `Tr 3` text, sub-1pt glyphs, `ca 0`, white fill, stealth Unicode, copyright/AI opt-out notices | Removes hidden traps and detects notices (`PreservePolicyNotices = true` default) |
| **Document-to-Markdown (`DocumentMarkdownConverter`)** | Zero-Python Markdown conversion for PDF (heading/bullet/code heuristics + page slicing), HTML, CSV, TSV, JSON, XML, and text with token-savings frontmatter | Reuses `Glacier.Scrape`'s `HtmlToMarkdownConverter` and `TextSanitizer` |
| **Native AOT MCP Server (`PdfMcpServer`)** | Stdio JSON-RPC `2024-11-05` server exposing `convert_to_markdown`, `inspect_document`, `sanitize_text`, and `ping` with directory/symlink containment | Zero reflection (`JsonDocument` + `Utf8JsonWriter`) |
| **Glyph Contact Sheets (`GlyphSheetRenderer`)** | Exports RGB24 PNG sheets showing glyph outlines, GIDs, recovered characters, and `post` checks | Parallel cell-localized analytical coverage + warm `GlyphAtlas` + SIMD `PngFilters` |

## Benchmarks

Measured in Release on Windows 11 (`.NET 10.0.16`, `24` logical cores) via `benchmarks/Glacier.Pdf.Benchmarks` (Holdout Courier New accuracy: **100.00%**):

| Benchmark | Mean (ms) | Median (ms) | Throughput (ops/s) | Total Alloc/op | Notes |
| :--- | ---: | ---: | ---: | ---: | :--- |
| `ReferenceBank_ColdBuild` | `52.617` | `52.318` | `19.0` | `60.38 MB` | `9` system fonts, `1,725` templates |
| `ClassifyFont_95Glyphs_Holdout` | `18.337` | `18.249` | `54.5` | `4.24 MB` | `95` glyphs vs `1,528` templates |
| `ExtractPdf_MultiPage_Flate` | `24.767` | `24.271` | `40.4` | `8.50 MB` | `472.0 KB` compressed multi-page PDF |
| `ExtractHtml_InlineWoff1` | `28.011` | `27.457` | `35.7` | `19.13 MB` | `624.7 KB` HTML + inline WOFF1 |
| `RenderGlyphSheet_95Glyphs_Png` | `10.728` | `10.767` | `93.2` | `895.6 KB` | `1024x1364` RGB24 PNG (`0/0/0` GC) |
| `TextSanitizer_100KB_Clean` | `0.221` | `0.218` | `4,527.6` | `208.6 KB` | `104.2 KB` clean fast path (`0/0/0` GC) |
| `TextSanitizer_100KB_Dirty` | `5.428` | `5.102` | `184.2` | `2.86 MB` | `104.4 KB` + stealth Unicode + notice |

See [docs/benchmarks.md](docs/benchmarks.md) for reproduction commands.

## Go Deeper

- [Tutorial 01: Getting Started](docs/tutorials/01_getting_started.md) — build, extract PDF/HTML text, and export a glyph contact sheet PNG
- [User Manual](docs/manual.md) — extraction APIs, `DocumentExtractionOptions`, `FontIntegrityReport`, and `glacier-pdf` CLI flags
- [Architecture](docs/architecture.md) — parsing, visual classification pipeline, and sanitization stages
- [Benchmarks](docs/benchmarks.md), [Demo Sample](samples/Glacier.Pdf.Demo/Program.cs), and [Changelog](CHANGELOG.md) — executed Release telemetry, offline sample, and release notes

## Part of the Glacier Ecosystem

`Glacier.Pdf` connects document ingestion to downstream [Glacier Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem) engines:

- [Glacier.Graphics](https://github.com/ian-cowley/Glacier.Graphics) — supplies `TrueTypeFont`, `AnalyticalCoverage`, `WoffDecoder`, `AdobeGlyphList`, SIMD PNG codecs, and PDF 1.7 creation
- [Glacier.Tensor](https://github.com/ian-cowley/Glacier.Tensor) — executes batched AVX-512 GEMM candidate scoring (`GemmKernels.MatMul`)
- [Glacier.Vector](https://github.com/ian-cowley/Glacier.Vector) — accelerates shift-NCC dot products (`DistanceKernels.DotProduct`)
- [Glacier.Scrape](https://github.com/ian-cowley/Glacier.Scrape) — supplies `CompactHtmlDocument` and SIMD `TextSanitizer`
- [Glacier.Rag](https://github.com/ian-cowley/Glacier.Rag) and [Glacier.DocTree](https://github.com/ian-cowley/Glacier.DocTree) — index recovered document text in GraphRAG and structured document trees

## Credits & Support

Created by **Ian Cowley** — **[Glacier Software](https://glaciersoftware.dev/)** · MIT License ([LICENSE](LICENSE))  
Developed with Antigravity (Google DeepMind) and Claude.

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
