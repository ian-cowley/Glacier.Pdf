# Tutorial 01: Getting Started with Glacier.Pdf

Follow this guide to build `Glacier.Pdf`, extract text from PDF or HTML documents, and generate a visual glyph inspection sheet.

## Prerequisites

- .NET 10 SDK or newer (`dotnet --version`)
- System TrueType reference fonts installed (Windows `cour.ttf` / `arial.ttf` or Linux Liberation / DejaVu fonts)

## 1. Build and Test from Source

```powershell
git clone https://github.com/ian-cowley/Glacier.Pdf.git
cd Glacier.Pdf
dotnet restore Glacier.Pdf.slnx
dotnet build Glacier.Pdf.slnx --configuration Release --no-restore
dotnet test tests/Glacier.Pdf.Tests/Glacier.Pdf.Tests.csproj --configuration Release --no-build
```

## 2. Extract and Inspect a PDF in C#

Reference `Glacier.Pdf` in your `.NET 10` project and call `PdfTextExtractor.ExtractFile`:

```csharp
using System;
using Glacier.Pdf.Documents;

var options = new DocumentExtractionOptions
{
    RemoveHiddenText = true,
    PreservePolicyNotices = true,
};

DocumentExtractionResult result = PdfTextExtractor.ExtractFile("input.pdf", options);

Console.WriteLine($"Remapped fonts detected: {result.HasRemappedFonts}");
Console.WriteLine($"Policy notice detected:  {result.PolicyNoticeDetected}");
Console.WriteLine(result.ExtractedText);
```

When a PDF contains corrupt `/ToUnicode` CMaps or remapped glyph IDs, `PdfTextExtractor` automatically classifies embedded TrueType outlines against `ReferenceFontBank.Default` and reconstructs readable characters.

## 3. Render a Font Inspection Contact Sheet

Inspect any `.ttf`, `.otf`, `.woff`, or `.woff2` file and export a `1024px`-wide RGB24 PNG contact sheet:

```powershell
dotnet run --no-build -c Release --project src/Glacier.Pdf.Cli -- inspect font.woff2 --glyph-sheet sheet.png --json
```

Or run the offline self-contained sample app:

```powershell
dotnet run --project samples/Glacier.Pdf.Demo/Glacier.Pdf.Demo.csproj -c Release
```

Next, read the [User Manual](../manual.md) for all API options and CLI flags.
