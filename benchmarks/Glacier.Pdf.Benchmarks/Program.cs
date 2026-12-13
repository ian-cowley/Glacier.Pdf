namespace Glacier.Pdf.Benchmarks;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Glacier.Pdf.Documents;
using Glacier.Pdf.Recognition;
using Glacier.Pdf.Tests.Fixtures;
using Glacier.Scrape.Sanitization;

internal sealed record BenchmarkMetric(
    string Name,
    int Iterations,
    double MeanMs,
    double MedianMs,
    double MinMs,
    double OpsPerSec,
    long TotalAllocBytesPerOp,
    int Gen0,
    int Gen1,
    int Gen2,
    string Notes);

internal static class Program
{
    private const string ScreenplaySample =
        "INT. MELBOURNE WRITERS' ROOM - DAY\n" +
        "RMIT University published typography benchmarks in December 2026 with 395 Courier-spaced glyphs. " +
        "I told 10 authors that O and 0 or l and I must still recover cleanly: \"Check line 101!\"\n" +
        "EXT. HELSINKI STUDIO - NIGHT\n" +
        "Human readers see crisp typewriter characters while parsers inspect remapped glyph codes.";

    public static int Main(string[] args)
    {
        Console.WriteLine($"Glacier.Pdf Benchmark Suite | .NET {Environment.Version} | Cores={Environment.ProcessorCount}");

        string courierPath = @"C:\Windows\Fonts\cour.ttf";
        if (!File.Exists(courierPath))
        {
            Console.Error.WriteLine($"Required system font not found: {courierPath}");
            return 1;
        }

        byte[] courierBytes = File.ReadAllBytes(courierPath);

        var (remappedTtf, _, remappedText) = TestDocumentFixtureBuilder.BuildRemappedFont(
            courierBytes, ScreenplaySample, TestPostTableMode.Strip, seed: 2026);
        byte[] remappedPdf = TestDocumentFixtureBuilder.BuildRemappedPdf(
            courierBytes,
            ScreenplaySample + "\f" + ScreenplaySample,
            TestPostTableMode.Strip,
            compressContentStream: true,
            includeHiddenAndNotice: true,
            seed: 4242);
        string remappedHtml = TestDocumentFixtureBuilder.BuildRemappedHtml(
            courierBytes,
            ScreenplaySample,
            useWoff1: true,
            postMode: TestPostTableMode.Strip,
            includeHiddenAndNotice: true,
            seed: 8080);

        string cleanText100KB = string.Concat(Enumerable.Repeat(
            "INT. MELBOURNE STUDIO - DAY\nGlacier PDF engine processed typography benchmarks in December 2026.\n", 1100));
        string dirtyText100KB = cleanText100KB + "\n" + TestDocumentFixtureBuilder.DefaultPolicyNotice + "\u200B\u200C\u200D";

        ReferenceFontBank defaultBank = ReferenceFontBank.Default;
        ReferenceFontBank holdoutBank = ReferenceFontBank.Create(new ReferenceBankOptions
        {
            ExcludeFamilies = ["Courier New"],
        });

        DocumentExtractionResult holdoutCheck = FontGlyphAnalyzer.RecoverText(
            remappedTtf, remappedText, new DocumentExtractionOptions { ReferenceBank = holdoutBank });
        double holdoutAccuracy = ComputeCharAccuracy(ScreenplaySample, holdoutCheck.ExtractedText) * 100.0;
        Console.WriteLine($"Holdout Courier New Accuracy: {holdoutAccuracy:0.00}%");

        FontClassificationResult preClassified = GlyphClassifier.ClassifyFont(remappedTtf, defaultBank);

        var results = new List<BenchmarkMetric>
        {
            Measure("ReferenceBank_ColdBuild", warmup: 1, iters: 3, () =>
            {
                using var b = ReferenceFontBank.Create();
            }, $"{defaultBank.LoadedFamilies.Count} fonts, {defaultBank.Templates.Count} templates"),

            Measure("ClassifyFont_95Glyphs_Holdout", warmup: 2, iters: 10, () =>
            {
                _ = GlyphClassifier.ClassifyFont(remappedTtf, holdoutBank);
            }, $"95 glyphs vs {holdoutBank.Templates.Count} templates"),

            Measure("ExtractPdf_MultiPage_Flate", warmup: 2, iters: 10, () =>
            {
                var r = PdfTextExtractor.ExtractBytes(remappedPdf);
                if (r.ExtractedText.Length == 0) throw new InvalidOperationException();
            }, $"{remappedPdf.Length / 1024.0:0.0} KB PDF"),

            Measure("ExtractHtml_InlineWoff1", warmup: 2, iters: 10, () =>
            {
                var r = HtmlDocumentTextExtractor.ExtractHtml(remappedHtml);
                if (r.ExtractedText.Length == 0) throw new InvalidOperationException();
            }, $"{remappedHtml.Length / 1024.0:0.0} KB HTML+WOFF1"),

            Measure("RenderGlyphSheet_95Glyphs_Png", warmup: 2, iters: 10, () =>
            {
                byte[] png = GlyphSheetRenderer.RenderContactSheetPng(remappedTtf, preClassified);
                if (png.Length == 0) throw new InvalidOperationException();
            }, "1024x1364 RGB24 PNG"),

            Measure("TextSanitizer_100KB_Clean", warmup: 5, iters: 50, () =>
            {
                var r = TextSanitizer.Sanitize(cleanText100KB);
                if (r.SanitizedText.Length == 0) throw new InvalidOperationException();
            }, $"{cleanText100KB.Length / 1024.0:0.0} KB clean"),

            Measure("TextSanitizer_100KB_Dirty", warmup: 5, iters: 50, () =>
            {
                var r = TextSanitizer.Sanitize(dirtyText100KB);
                if (r.SanitizedText.Length == 0) throw new InvalidOperationException();
            }, $"{dirtyText100KB.Length / 1024.0:0.0} KB + ZWSP + policy notice")
        };

        Console.WriteLine();
        Console.WriteLine("| Benchmark | Mean (ms) | Median (ms) | Min (ms) | Throughput (ops/s) | Total Alloc/op | GC (0/1/2) | Notes |");
        Console.WriteLine("| :--- | ---: | ---: | ---: | ---: | ---: | :---: | :--- |");
        foreach (var b in results)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| `{b.Name}` | {b.MeanMs:0.000} | {b.MedianMs:0.000} | {b.MinMs:0.000} | {b.OpsPerSec:0.0} | {FormatBytes(b.TotalAllocBytesPerOp)} | {b.Gen0}/{b.Gen1}/{b.Gen2} | {b.Notes} |"));
        }

        return 0;
    }

    private static BenchmarkMetric Measure(string name, int warmup, int iters, Action action, string notes)
    {
        for (int i = 0; i < warmup; i++) action();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        int g0Before = GC.CollectionCount(0);
        int g1Before = GC.CollectionCount(1);
        int g2Before = GC.CollectionCount(2);

        double[] samplesMs = new double[iters];
        long totalAllocBefore = GC.GetTotalAllocatedBytes(precise: true);

        for (int i = 0; i < iters; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            action();
            long t1 = Stopwatch.GetTimestamp();
            samplesMs[i] = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
        }

        long totalAllocAfter = GC.GetTotalAllocatedBytes(precise: true);
        int g0 = GC.CollectionCount(0) - g0Before;
        int g1 = GC.CollectionCount(1) - g1Before;
        int g2 = GC.CollectionCount(2) - g2Before;

        Array.Sort(samplesMs);
        double mean = samplesMs.Average();
        double median = samplesMs[iters / 2];
        double min = samplesMs[0];
        double opsPerSec = mean > 0 ? 1000.0 / mean : 0;

        return new BenchmarkMetric(
            name, iters, mean, median, min, opsPerSec,
            Math.Max(0, (totalAllocAfter - totalAllocBefore) / iters),
            g0, g1, g2, notes);
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.00} MB",
        >= 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes} B",
    };

    private static double ComputeCharAccuracy(string expected, string actual)
    {
        string e = expected.Replace("\r\n", "\n").Trim();
        string a = actual.Replace("\r\n", "\n").Trim();
        int len = Math.Max(e.Length, a.Length);
        if (len == 0) return 1.0;
        int minLen = Math.Min(e.Length, a.Length);
        int matches = 0;
        for (int i = 0; i < minLen; i++) if (e[i] == a[i]) matches++;
        return (double)matches / len;
    }
}
