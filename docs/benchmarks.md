# Glacier.Pdf Benchmarks

## Reproduction

Run the benchmark suite from the repository root with `.NET 10`:

```powershell
dotnet restore Glacier.Pdf.slnx
dotnet build Glacier.Pdf.slnx --configuration Release --no-restore
dotnet run --project benchmarks/Glacier.Pdf.Benchmarks --configuration Release --no-build
```

## Measured Release Telemetry

Executed on Windows 11 (`.NET 10.0.16`, `24` logical cores) measuring unseen holdout `Courier New` recovery (excluded from `ReferenceFontBank`) alongside PDF/HTML extraction, PNG sheet rendering, and 100 KB sanitization:

- **Holdout Courier New Accuracy:** `100.00%`

| Benchmark | Mean (ms) | Median (ms) | Min (ms) | Throughput (ops/s) | Total Alloc/op | GC (0/1/2) | Notes |
| :--- | ---: | ---: | ---: | ---: | ---: | :---: | :--- |
| `ReferenceBank_ColdBuild` | `52.617` | `52.318` | `44.995` | `19.0` | `60.38 MB` | `27/15/1` | `9` fonts, `1,725` templates |
| `ClassifyFont_95Glyphs_Holdout` | `18.337` | `18.249` | `16.512` | `54.5` | `4.24 MB` | `5/3/0` | `95` glyphs vs `1,528` templates |
| `ExtractPdf_MultiPage_Flate` | `24.767` | `24.271` | `21.412` | `40.4` | `8.50 MB` | `6/4/0` | `472.0 KB` PDF |
| `ExtractHtml_InlineWoff1` | `28.011` | `27.457` | `25.683` | `35.7` | `19.13 MB` | `7/5/1` | `624.7 KB` HTML + WOFF1 |
| `RenderGlyphSheet_95Glyphs_Png` | `10.728` | `10.767` | `9.821` | `93.2` | `895.6 KB` | `0/0/0` | `1024x1364` RGB24 PNG |
| `TextSanitizer_100KB_Clean` | `0.221` | `0.218` | `0.216` | `4,527.6` | `208.6 KB` | `0/0/0` | `104.2 KB` clean |
| `TextSanitizer_100KB_Dirty` | `5.428` | `5.102` | `4.877` | `184.2` | `2.86 MB` | `15/0/0` | `104.4 KB` + stealth Unicode + policy notice |
