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
    [Fact]
    public void Run_Help_ReturnsZeroAndPrintsCommands()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int code = CliApplication.Run(["--help"], stdout, stderr);

        Assert.Equal(0, code);
        string text = stdout.ToString();
        Assert.Contains("extract", text);
        Assert.Contains("markdown", text);
        Assert.Contains("inspect", text);
        Assert.Contains("sanitize", text);
        Assert.Contains("mcp", text);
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
        string courPath = TestFontResolver.RequirePrimaryMonospacePath();
        string tempPdf = Path.Combine(Path.GetTempPath(), $"glacier_pdf_doc_{Guid.NewGuid():N}.pdf");
        string tempPng = Path.Combine(Path.GetTempPath(), $"glacier_pdf_sheet_{Guid.NewGuid():N}.png");
        try
        {
            byte[] cour = File.ReadAllBytes(courPath);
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
            int inspectCode = CliApplication.Run(["inspect", courPath, "--glyph-sheet", tempPng, "--json"], inspectOut, inspectErr);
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

    [Fact]
    public void Run_MarkdownAndMcp_ReturnValidOutputAndJsonRpc()
    {
        string courPath = TestFontResolver.RequirePrimaryMonospacePath();
        string tempPdf = Path.Combine(Path.GetTempPath(), $"glacier_pdf_mdcli_{Guid.NewGuid():N}.pdf");
        try
        {
            byte[] cour = File.ReadAllBytes(courPath);
            byte[] pdf = TestDocumentFixtureBuilder.BuildNormalPdf(cour, "CLI page one.\fCLI page two.");
            File.WriteAllBytes(tempPdf, pdf);

            using var mdOut = new StringWriter();
            using var mdErr = new StringWriter();
            int mdCode = CliApplication.Run(["markdown", tempPdf, "--pages", "2", "--json"], mdOut, mdErr);
            Assert.Equal(0, mdCode);

            using JsonDocument mdDoc = JsonDocument.Parse(mdOut.ToString());
            Assert.Equal("PDF", mdDoc.RootElement.GetProperty("sourceKind").GetString());
            Assert.Equal(2, mdDoc.RootElement.GetProperty("pageCount").GetInt32());
            Assert.Equal(1, mdDoc.RootElement.GetProperty("includedPageCount").GetInt32());
            string mdText = mdDoc.RootElement.GetProperty("markdown").GetString() ?? string.Empty;
            Assert.Contains("CLI page two.", mdText);
            Assert.DoesNotContain("CLI page one.", mdText);

            string rpcIn = """
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}
                {"jsonrpc":"2.0","id":2,"method":"ping"}
                """;
            using var mcpIn = new StringReader(rpcIn);
            using var mcpOut = new StringWriter();
            using var mcpErr = new StringWriter();
            int mcpCode = CliApplication.Run(["mcp", "--allowed-dir", Path.GetTempPath()], mcpOut, mcpErr, mcpIn);
            Assert.Equal(0, mcpCode);

            string[] lines = mcpOut.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(2, lines.Length);
            using JsonDocument init = JsonDocument.Parse(lines[0]);
            Assert.Equal("Glacier.Pdf", init.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
            using JsonDocument ping = JsonDocument.Parse(lines[1]);
            Assert.Equal(2, ping.RootElement.GetProperty("id").GetInt32());
        }
        finally
        {
            if (File.Exists(tempPdf)) File.Delete(tempPdf);
        }
    }
}
