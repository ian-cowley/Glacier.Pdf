# Changelog

All notable changes to `Glacier.Pdf` are documented here.

## v1.0.1 (2026-12-15)

- **Dependency Alignment:** Aligned `Glacier.Graphics`, `Glacier.Scrape`, `Glacier.Tensor`, and `Glacier.Vector` package dependencies to `2.0.0`.

## v1.0.0 (2026-12-13)

- Added pure-managed PDF reader (`PdfDocumentParser`) supporting xref tables, PDF 1.5+ cross-reference streams, `/ObjStm` compressed object streams, `/FlateDecode` (including PNG predictors), `/ASCIIHexDecode`, `/ASCII85Decode`, and `/ToUnicode` CMaps.
- Added visual font integrity analysis and recovery (`GlyphFeatureExtractor`, `ReferenceFontBank`, `GlyphClassifier`, `ContextualGlyphRefiner`) backed by `Glacier.Graphics`, `Glacier.Tensor`, and `Glacier.Vector`.
- Added PDF, HTML `@font-face`, and standalone font extractors (`PdfTextExtractor`, `HtmlDocumentTextExtractor`, `FontGlyphAnalyzer`) integrated with `Glacier.Scrape.Sanitization.TextSanitizer` (`PreservePolicyNotices = true` by default).
- Added parallel RGB24 PNG diagnostic contact sheet renderer (`GlyphSheetRenderer`).
- Added Native AOT CLI (`glacier-pdf`) supporting `extract`, `inspect`, and `sanitize` commands with zero-reflection `Utf8JsonWriter` output.
