# Glacier.Pdf Architecture

`Glacier.Pdf` separates low-level document parsing, visual glyph recovery, contextual disambiguation, and stealth-text sanitization into pure managed `.NET 10` stages with zero native dependencies.

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {
  'background': '#0f1014',
  'primaryColor': '#181a20',
  'primaryTextColor': '#e5e7eb',
  'primaryBorderColor': '#06b6d4',
  'lineColor': '#8b93a3',
  'secondaryColor': '#131419',
  'tertiaryColor': '#1e2028',
  'fontFamily': 'Inter, Segoe UI, sans-serif'
}}}%%
flowchart LR
    In["PDF / HTML / Font Bytes"] --> Parse["PdfDocumentParser / CompactHtmlDocument"]
    Parse --> FontNorm["WoffDecoder + SfntFontParser"]
    FontNorm --> Raster["GlyphFeatureExtractor (Glacier.Graphics)"]
    Raster --> Gemm["GlyphClassifier: AVX-512 GEMM (Glacier.Tensor)"]
    Gemm --> Fine["Top-64 Chamfer + Shift-NCC (Glacier.Vector)"]
    Fine --> Ctx["ContextualGlyphRefiner"]
    Ctx --> San["TextSanitizer (Glacier.Scrape)"]
    San --> Out["DocumentExtractionResult + PNG Sheet"]

    style In fill:#131419,stroke:#8b93a3,color:#e5e7eb
    style Parse fill:#181a20,stroke:#10b981,color:#e5e7eb
    style FontNorm fill:#181a20,stroke:#10b981,color:#e5e7eb
    style Raster fill:#181a20,stroke:#06b6d4,color:#e5e7eb
    style Gemm fill:#181a20,stroke:#8b5cf6,color:#e5e7eb
    style Fine fill:#181a20,stroke:#06b6d4,color:#e5e7eb
    style Ctx fill:#181a20,stroke:#06b6d4,color:#e5e7eb
    style San fill:#181a20,stroke:#10b981,color:#e5e7eb
    style Out fill:#181a20,stroke:#06b6d4,color:#e5e7eb
```

## Module Responsibilities

- **`Glacier.Pdf.Fonts` (`SfntFontParser`, `SfntBinaryPrimitives`)**: Extracts `cmap` (formats 0/4/6/12), `post` glyph names, `hmtx`, `head`, `hhea`, `maxp`, `OS/2`, and `name` tables while delegating WOFF1/WOFF2/CFF decoding and AGL resolution to `Glacier.Graphics.Text`.
- **`Glacier.Pdf.Recognition`**:
  - `GlyphFeatureExtractor` flattens TrueType glyph contours into `48x48` baseline-normalized grids with `AnalyticalCoverage`, `[ThreadStatic]` scratch buffers, SIMD Gaussian blur, distance transforms, HOG descriptors, and connected-component / hole counts.
  - `ReferenceFontBank` packs reference font templates into 64-byte aligned `Tensor<float>` matrices and Structure-of-Arrays (SoA) metadata buffers.
  - `GlyphClassifier` scores unknown glyphs against reference templates with batched `GemmKernels.MatMul`, prunes to Top-64 candidates, refines with Chamfer distance and 4-shift `DistanceKernels.DotProduct`, gates `post` glyph-name boosts by visual agreement, and detects remapped fonts.
  - `ContextualGlyphRefiner` resolves confusable pairs (`l`/`I`/`1`, `O`/`0`, punctuation, casing) across full document token streams using bigrams, casing, digit adjacency, and bijection penalties.
- **`Glacier.Pdf.Documents`**:
  - `PdfDocumentParser` and `PdfTextExtractor` walk page content streams, filter invisible rendering operators, check `/ToUnicode` integrity, and return clean text plus `FontIntegrityReport` metadata.
  - `HtmlDocumentTextExtractor` extracts inline or local `@font-face` fonts via `CompactHtmlDocument`, strips scripts and hidden CSS nodes, and applies `TextSanitizer`.
  - `GlyphSheetRenderer` rasterizes all classified glyphs in parallel across disjoint cell bounds and encodes RGB24 PNGs using SIMD `PngFilters` and `PngEncoder.ComputeCrc`.
