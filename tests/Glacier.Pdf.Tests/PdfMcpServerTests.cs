namespace Glacier.Pdf.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Glacier.Pdf.Mcp;
using Glacier.Pdf.Tests.Fixtures;
using Xunit;

public class PdfMcpServerTests
{
    [Fact]
    public async Task Server_HandlesInitializePingToolsListAndErrors()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"glacier_pdf_mcp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string requests = string.Join('\n',
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
                """{"jsonrpc":"2.0","id":2,"method":"ping"}""",
                """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""",
                """{"jsonrpc":"2.0","id":4,"method":"unknown/method"}""",
                """{"jsonrpc":"2.0","id":5,"method":"tools/call"}""",
                "{not-valid-json");

            using var reader = new StringReader(requests);
            using var writer = new StringWriter();
            using var server = new PdfMcpServer(reader, writer, tempDir);

            await server.RunAsync();

            string[] lines = writer.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(6, lines.Length);

            using (JsonDocument initDoc = JsonDocument.Parse(lines[0]))
            {
                Assert.Equal(1, initDoc.RootElement.GetProperty("id").GetInt32());
                Assert.Equal("2024-11-05", initDoc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
                Assert.Equal("Glacier.Pdf", initDoc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
            }

            using (JsonDocument pingDoc = JsonDocument.Parse(lines[1]))
            {
                Assert.Equal(2, pingDoc.RootElement.GetProperty("id").GetInt32());
                Assert.True(pingDoc.RootElement.TryGetProperty("result", out _));
            }

            using (JsonDocument listDoc = JsonDocument.Parse(lines[2]))
            {
                var names = listDoc.RootElement.GetProperty("result").GetProperty("tools")
                    .EnumerateArray()
                    .Select(t => t.GetProperty("name").GetString())
                    .ToArray();
                Assert.Contains("convert_to_markdown", names);
                Assert.Contains("inspect_document", names);
                Assert.Contains("sanitize_text", names);
                Assert.Contains("ping", names);
            }

            using (JsonDocument unknownDoc = JsonDocument.Parse(lines[3]))
                Assert.Equal(-32601, unknownDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());

            using (JsonDocument badCallDoc = JsonDocument.Parse(lines[4]))
                Assert.Equal(-32602, badCallDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());

            using (JsonDocument parseErrDoc = JsonDocument.Parse(lines[5]))
                Assert.Equal(-32700, parseErrDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Server_ToolsConvertInspectSanitize_AndEnforcePathContainment()
    {
        string rootTemp = Path.Combine(Path.GetTempPath(), $"glacier_pdf_mcp_sec_{Guid.NewGuid():N}");
        string allowedDir = Path.Combine(rootTemp, "allowed");
        Directory.CreateDirectory(allowedDir);
        try
        {
            byte[] cour = File.ReadAllBytes(TestFontResolver.RequirePrimaryMonospacePath());
            byte[] pdf = TestDocumentFixtureBuilder.BuildNormalPdf(cour, "MCP PDF page one.\fMCP PDF page two.");
            string pdfPath = Path.Combine(allowedDir, "doc.pdf");
            File.WriteAllBytes(pdfPath, pdf);

            string outsidePath = Path.Combine(rootTemp, "secret.txt");
            File.WriteAllText(outsidePath, "TOP SECRET", Encoding.UTF8);

            string requests = string.Join('\n',
                """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"convert_to_markdown","arguments":{"path":"doc.pdf","start_page":2,"end_page":2,"include_frontmatter":true}}}""",
                """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"inspect_document","arguments":{"path":"doc.pdf"}}}""",
                """{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"sanitize_text","arguments":{"text":"Hello\u200B world"}}}""",
                """{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"convert_to_markdown","arguments":{"path":"../secret.txt"}}}""",
                """{"jsonrpc":"2.0","id":14,"method":"tools/call","params":{"name":"ping","arguments":{}}}""");

            using var reader = new StringReader(requests);
            using var writer = new StringWriter();
            using var server = new PdfMcpServer(reader, writer, allowedDir, allowAnyPath: false);

            await server.RunAsync();

            string[] lines = writer.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(5, lines.Length);

            using (JsonDocument convDoc = JsonDocument.Parse(lines[0]))
            {
                Assert.False(convDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
                string md = convDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "";
                Assert.Contains("MCP PDF page two.", md);
                Assert.DoesNotContain("MCP PDF page one.", md);
            }

            using (JsonDocument inspDoc = JsonDocument.Parse(lines[1]))
            {
                Assert.False(inspDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
                string payload = inspDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "{}";
                using JsonDocument inner = JsonDocument.Parse(payload);
                Assert.Equal("PDF", inner.RootElement.GetProperty("sourceKind").GetString());
                Assert.Equal(2, inner.RootElement.GetProperty("pageCount").GetInt32());
                Assert.True(inner.RootElement.GetProperty("estimatedTokenSavingsPercent").GetDouble() > 90.0);
            }

            using (JsonDocument sanDoc = JsonDocument.Parse(lines[2]))
            {
                Assert.False(sanDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
                string payload = sanDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "{}";
                using JsonDocument inner = JsonDocument.Parse(payload);
                Assert.Equal("Hello world", inner.RootElement.GetProperty("sanitizedText").GetString());
            }

            using (JsonDocument escDoc = JsonDocument.Parse(lines[3]))
            {
                Assert.True(escDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
                string err = escDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "";
                Assert.Contains("escapes allowed directory", err);
            }

            using (JsonDocument pingToolDoc = JsonDocument.Parse(lines[4]))
            {
                Assert.False(pingToolDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
                string payload = pingToolDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "{}";
                using JsonDocument inner = JsonDocument.Parse(payload);
                Assert.Equal("ok", inner.RootElement.GetProperty("status").GetString());
            }

            // Explicit allowAnyPath opt-in allows reading outsidePath.
            string optInReq = JsonSerializer.SerializeToElement(outsidePath).GetRawText();
            string optInLine = $"{{\"jsonrpc\":\"2.0\",\"id\":20,\"method\":\"tools/call\",\"params\":{{\"name\":\"convert_to_markdown\",\"arguments\":{{\"path\":{optInReq},\"include_frontmatter\":false}}}}}}";
            using var reader2 = new StringReader(optInLine);
            using var writer2 = new StringWriter();
            using var server2 = new PdfMcpServer(reader2, writer2, allowedDir, allowAnyPath: true);
            await server2.RunAsync();

            using JsonDocument optInDoc = JsonDocument.Parse(writer2.ToString().Trim());
            Assert.False(optInDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Equal("TOP SECRET", optInDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        }
        finally
        {
            if (Directory.Exists(rootTemp)) Directory.Delete(rootTemp, recursive: true);
        }
    }
}
