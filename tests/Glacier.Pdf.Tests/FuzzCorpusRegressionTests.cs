namespace Glacier.Pdf.Tests;

using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using Glacier.Pdf.Documents;
using Glacier.Pdf.Fonts;
using Xunit;

/// <summary>
/// Deterministic regression suite committing the PDF and SFNT adversarial fuzz payloads
/// from the Phase 1 parser audit (including a valid-xref 70 MiB FlateDecode space-bomb).
/// </summary>
public sealed class FuzzCorpusRegressionTests
{
    [Fact]
    public void Pdf_TruncatedHeaderOnly_ReturnsEmptyTextWithWarning()
    {
        var result = PdfTextExtractor.ExtractBytes("%PDF-1.7\n"u8.ToArray());

        Assert.Equal(0, result.ExtractedText.Length);
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void Pdf_ValidXref70MiBFlateDecodeSpaceBomb_ThrowsInvalidDataException()
    {
        // Stream 70 MiB of spaces using a 64 KiB chunk buffer to avoid holding a 70 MiB LOH allocation alive.
        byte[] chunk = new byte[64 * 1024];
        Array.Fill(chunk, (byte)' ');

        byte[] compressed;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                for (int i = 0; i < (70 * 1024 * 1024) / chunk.Length; i++)
                {
                    zs.Write(chunk);
                }
            }
            compressed = zms.ToArray();
        }

        byte[] pdfBytes;
        using (var pdf = new MemoryStream())
        {
            void WriteAscii(string s)
            {
                byte[] b = Encoding.ASCII.GetBytes(s);
                pdf.Write(b, 0, b.Length);
            }

            WriteAscii("%PDF-1.4\n");
            long[] offs = new long[5];
            offs[1] = pdf.Position;
            WriteAscii("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
            offs[2] = pdf.Position;
            WriteAscii("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
            offs[3] = pdf.Position;
            WriteAscii("3 0 obj\n<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>\nendobj\n");
            offs[4] = pdf.Position;
            WriteAscii($"4 0 obj\n<< /Length {compressed.Length} /Filter /FlateDecode >>\nstream\n");
            pdf.Write(compressed, 0, compressed.Length);
            WriteAscii("\nendstream\nendobj\n");
            long xrefPos = pdf.Position;
            WriteAscii("xref\n0 5\n0000000000 65535 f \n");
            for (int i = 1; i <= 4; i++)
            {
                WriteAscii($"{offs[i]:D10} 00000 n \n");
            }
            WriteAscii($"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
            pdfBytes = pdf.ToArray();
        }

        Assert.Throws<InvalidDataException>(() => PdfTextExtractor.ExtractBytes(pdfBytes));
    }

    [Fact]
    public void Sfnt_NumTables65535On16ByteBuffer_ThrowsInvalidDataException()
    {
        byte[] buf = new byte[16];
        buf[1] = 1; // sfntVersion 0x00010000
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 65535);

        Assert.Throws<InvalidDataException>(() => SfntFontParser.Parse(buf));
    }

    [Fact]
    public void Pdf_UnmatchedDictCloseDelimiter_TerminatesWithoutInfiniteLoop()
    {
        // Regression from SharpFuzz/libFuzzer: lone '>' delimiter inside dictionary caused infinite loop.
        byte[] pdfBytes = Convert.FromBase64String(
            "JVBERi0xLjQKMSAwIG9iago8PCAvVHlwZSAvQ2F0YWxvZyAvUGFnZXMgMiAwIFIgPz4KZW5kb2JqCjIiMCBvYmoKPDwgL1R5cGUgL1BhZ2VzIC9LaWRzIFtdIC9Db3VudCAwID4+CmVuZG9iagolJUVPRgo=");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = PdfTextExtractor.ExtractBytes(pdfBytes);
        sw.Stop();

        Assert.NotNull(result);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Malformed PDF took {sw.ElapsedMilliseconds} ms (limit 2000 ms).");
    }

    [Fact]
    public void Sfnt_SignedInt32OffsetLengthOverflow_DoesNotThrowArgumentException()
    {
        // Regression from SharpFuzz/libFuzzer: signed int32 offset + length overflow bypassed bounds guard
        // and caused Buffer.BlockCopy to throw ArgumentException.
        byte[] sfntBytes = Convert.FromBase64String("AAEAAAABAAAAANjYW9jY2AD///8uTmhoaGgAAAA=");

        try
        {
            var font = SfntFontParser.Parse(sfntBytes);
            Assert.NotNull(font);
        }
        catch (InvalidDataException)
        {
            // Expected for invalid/malformed SFNT table payloads.
        }
    }
}
