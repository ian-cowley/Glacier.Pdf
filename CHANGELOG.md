# Changelog

All notable changes to `Glacier.Pdf` are documented here.

## v1.1.0 (2026-12-30)

- **Pillar 23 PDF-to-Markdown Triage & Token Gate (`PR #27`, `PR #29`, `PR #31`):** Added scanned/chart-heavy page triage (`RequiresImageInput`, `ImageInputReason`, `PagesRequiringImageInput`, `image_input_pages` YAML frontmatter, `PdfMcpServer` `inspect_document` field), `>= 35%` token-savings regression benchmark gate, and NuGet publish workflow.
- Added page-level extraction metadata (`ExtractedDocumentPage`, `ExtractedTextLine`, `DocumentExtractionResult.Pages`, `PageCount`) to `PdfTextExtractor` while keeping `ExtractedText` output unchanged.
- Added zero-Python `DocumentMarkdownConverter` (`Glacier.Pdf.Markdown`) converting PDF (heading/bullet/monospace heuristics, page slicing, token-savings YAML frontmatter), HTML (via `Glacier.Scrape.Extract.HtmlToMarkdownConverter`), CSV/TSV (GFM tables), JSON, XML, and text/Markdown.
- Added Native AOT stdio MCP server `PdfMcpServer` (`Glacier.Pdf.Mcp`, protocol `2024-11-05`) with `convert_to_markdown`, `inspect_document`, `sanitize_text`, and `ping` tools, plus directory and symlink containment checks (`--allow-any-path` opt-in).
- Added `glacier-pdf markdown` (alias `md`), `glacier-pdf mcp`, and `--format markdown` / `md` on `extract`.

## v1.0.1 (2026-12-15)

- **Dependency Alignment:** Aligned `Glacier.Graphics`, `Glacier.Scrape`, `Glacier.Tensor`, and `Glacier.Vector` package dependencies to `2.0.0`.

## v1.0.0 (2026-12-13)

- Added pure-managed PDF reader (`PdfDocumentParser`) supporting xref tables, PDF 1.5+ cross-reference streams, `/ObjStm` compressed object streams, `/FlateDecode` (including PNG predictors), `/ASCIIHexDecode`, `/ASCII85Decode`, and `/ToUnicode` CMaps.
- Added visual font integrity analysis and recovery (`GlyphFeatureExtractor`, `ReferenceFontBank`, `GlyphClassifier`, `ContextualGlyphRefiner`) backed by `Glacier.Graphics`, `Glacier.Tensor`, and `Glacier.Vector`.
- Added PDF, HTML `@font-face`, and standalone font extractors (`PdfTextExtractor`, `HtmlDocumentTextExtractor`, `FontGlyphAnalyzer`) integrated with `Glacier.Scrape.Sanitization.TextSanitizer` (`PreservePolicyNotices = true` by default).
- Added parallel RGB24 PNG diagnostic contact sheet renderer (`GlyphSheetRenderer`).
- Added Native AOT CLI (`glacier-pdf`) supporting `extract`, `inspect`, and `sanitize` commands with zero-reflection `Utf8JsonWriter` output.
