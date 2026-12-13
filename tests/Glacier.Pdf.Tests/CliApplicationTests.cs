namespace Glacier.Pdf.Tests;

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Glacier.Pdf.Cli;
using Glacier.Pdf.Tests.Fixtures;
using Xunit;

public class CliApplicationTests
{
    private const string CourierPath = @"C:\Windows\Fonts\cour.ttf";

    [Fact]
    public void Run_Help_ReturnsZeroAndPrintsCommands()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int code = CliApplication.Run(["--help"], stdout, stderr);

        Assert.Equal(0, code);
        string text = stdout.ToString();
        Assert.Contains("extract", text);
        Assert.Contains("inspect", text);
        Assert.Contains("sanitize", text);
        Assert.DoesNotContain("scramble", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Run_Sanitize_PreservesNoticeByDefault_AndWritesValidJson()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"glacier_pdf_sanitize_{Guid.NewGuid():N}.txt");
        try
        {
            string input = $"Line\u200B one.\n\n{TestDocumentFixtureBuilder.DefaultPolicyNotice}";
            File.WriteAllText(tempFile, input, Encoding.UTF8);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int code = CliApplication.Run(["sanitize", tempFile, "--json"], stdout, stderr);
            Assert.Equal(0, code);

            using JsonDocument doc = JsonDocument.Parse(stdout.ToString());
            Assert.True(doc.RootElement.GetProperty("policyNoticeDetected").GetBoolean());
            string sanitizedText = doc.RootElement.GetProperty("sanitizedText").GetString() ?? string.Empty;
            Assert.DoesNotContain("\u200B", sanitizedText, StringComparison.Ordinal);
            Assert.Contains("has not given permission", sanitizedText);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void Run_InspectFontAndExtractPdf_ReturnsValidJsonAndPng()
    {
        if (!File.Exists(CourierPath)) return;

        string tempPdf = Path.Combine(Path.GetTempPath(), $"glacier_pdf_doc_{Guid.NewGuid():N}.pdf");
        string tempPng = Path.Combine(Path.GetTempPath(), $"glacier_pdf_sheet_{Guid.NewGuid():N}.png");
        try
        {
            byte[] cour = File.ReadAllBytes(CourierPath);
            byte[] pdf = TestDocumentFixtureBuilder.BuildNormalPdf(cour, "Hello Glacier CLI.");
            File.WriteAllBytes(tempPdf, pdf);

            using var extractOut = new StringWriter();
            using var extractErr = new StringWriter();
            int extractCode = CliApplication.Run(["extract", tempPdf, "--format", "json"], extractOut, extractErr);
            Assert.Equal(0, extractCode);

            using JsonDocument extractDoc = JsonDocument.Parse(extractOut.ToString());
            Assert.Equal("PDF", extractDoc.RootElement.GetProperty("sourceKind").GetString());
            Assert.Contains("Hello Glacier CLI.", extractDoc.RootElement.GetProperty("extractedText").GetString());

            using var inspectOut = new StringWriter();
            using var inspectErr = new StringWriter();
            int inspectCode = CliApplication.Run(["inspect", CourierPath, "--glyph-sheet", tempPng, "--json"], inspectOut, inspectErr);
            Assert.Equal(0, inspectCode);
            Assert.True(File.Exists(tempPng));
            byte[] png = File.ReadAllBytes(tempPng);
            Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        }
        finally
        {
            if (File.Exists(tempPdf)) File.Delete(tempPdf);
            if (File.Exists(tempPng)) File.Delete(tempPng);
        }
    }
}
