# Glacier.Pdf User Manual

---

## 1. Extraction APIs (`Glacier.Pdf.Documents`)

### PDF Extraction (`PdfTextExtractor`)

```csharp
DocumentExtractionResult result = PdfTextExtractor.ExtractFile("statement.pdf", options);
DocumentExtractionResult fromBytes = PdfTextExtractor.ExtractBytes(pdfBytes, options);
```

- Parses page trees, `/Form` XObjects, graphics states (`q`/`Q`, `cm`, `Tf`, `TL`, `Tr`, `g`, `rg`, `ca`), and text operators (`Tj`, `TJ`, `'`, `"`).
- Flags hidden runs (`Tr 3`, sub-1pt text, `ca 0`, white fill) as `SanitizationFinding` entries.
- Compares `/ToUnicode` mappings against visual classifications; when mismatch rates exceed `25%` or mappings target Private Use Areas, recovered glyph identities replace the corrupt CMap text.

### HTML `@font-face` Extraction (`HtmlDocumentTextExtractor`)

```csharp
DocumentExtractionResult htmlRes = HtmlDocumentTextExtractor.ExtractFile("article.html", options);
DocumentExtractionResult htmlMem = HtmlDocumentTextExtractor.ExtractHtml(htmlText, options);
```

- Parses HTML into `CompactHtmlDocument`, resolves `<style>` and local stylesheet `<link>` rules, decodes inline base64 or local font assets (`TTF`, `WOFF1`, `WOFF2`) through `WoffDecoder`, removes `<script>` nodes, event attributes (`oncopy`, `oncut`, `oncontextmenu`, `onselectstart`, `onkeydown`), and hidden CSS elements, and outputs both `ExtractedText` and `SanitizedHtml`.

### Standalone Font Analysis & Contact Sheets

```csharp
DocumentExtractionResult recovered = FontGlyphAnalyzer.RecoverText(fontBytes, text, options);
var (classification, report) = FontGlyphAnalyzer.InspectFont(fontBytes, options);
byte[] pngBytes = GlyphSheetRenderer.RenderContactSheetPng(fontBytes, classification);
```

---

## 2. Options and Models (`DocumentExtractionOptions`)

| Property | Default | Purpose |
| :--- | :---: | :--- |
| `ReferenceFontBytes` | `null` | Optional exact unscrambled reference font for Stage 0 outline matching |
| `ReferenceBank` | `null` | Custom `ReferenceFontBank` instance (defaults to `ReferenceFontBank.Default`) |
| `ForceVisualRecovery` | `false` | Runs visual glyph classification on all embedded fonts regardless of `cmap` status |
| `RemoveHiddenText` | `true` | Strips hidden PDF operators, `<script>` nodes, and hidden CSS elements |
| `PreservePolicyNotices` | `true` | Preserves detected AI/copyright notices in text while setting `PolicyNoticeDetected = true` |
| `BaseDirectory` | `null` | Base folder used to resolve relative HTML CSS and font file URIs |

`DocumentExtractionResult` exposes `ExtractedText`, `SanitizedHtml`, `SourceKind`, `HasRemappedFonts`, `PolicyNoticeDetected`, `Fonts` (`IReadOnlyList<FontIntegrityReport>`), `Findings` (`IReadOnlyList<SanitizationFinding>`), and `Warnings`.

---

## 3. Native AOT CLI (`glacier-pdf`)

### `extract`

```powershell
glacier-pdf extract input.pdf -o out.txt --verbose
glacier-pdf extract page.html --format html -o clean.html
glacier-pdf extract --font remapped.woff2 --text-file encoded.txt --ref-font CourierNew.ttf
```

Flags: `-o|--output <path>`, `--format <text|html|json>`, `--report <path>`, `--ref-font <path>`, `--font <path>`, `--text <str>`, `--text-file <path>`, `--force-visual`, `--keep-hidden`, `--omit-policy-notices`, `--verbose`.

### `inspect`

```powershell
glacier-pdf inspect input.pdf --json
glacier-pdf inspect remapped.woff2 --glyph-sheet contact.png
```

### `sanitize`

```powershell
glacier-pdf sanitize input.txt --json
glacier-pdf sanitize input.txt -o clean.txt --omit-policy-notices
```
