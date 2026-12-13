namespace Glacier.Pdf.Documents;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Glacier.Graphics;
using Glacier.Graphics.Codecs.Png;
using Glacier.Graphics.Raster;
using Glacier.Graphics.Text;
using Glacier.Graphics.Vector;
using Glacier.Pdf.Recognition;

/// <summary>
/// Renders diagnostic PNG contact sheets displaying classified glyph outlines, GIDs,
/// declared code points, recovered characters, and confidence scores using pure-managed <c>Glacier.Graphics</c>.
/// </summary>
public static class GlyphSheetRenderer
{
    private const int SheetCols = 8;
    private const int SheetCellW = 128;
    private const int SheetCellH = 110;
    private const int SheetHeaderH = 44;

    private static readonly Font s_titleFont = new(15f);
    private static readonly Font s_labelFont = new(11f);
    private static readonly Font s_charFont = new(17f);

    private static readonly Rgba32 s_bgColor = new(248, 250, 252);
    private static readonly Rgba32 s_borderColor = new(203, 213, 225);
    private static readonly Rgba32 s_textColor = new(15, 23, 42);
    private static readonly Rgba32 s_mutedColor = new(100, 116, 139);
    private static readonly Rgba32 s_accentColor = new(2, 132, 199);
    private static readonly Rgba32 s_warnColor = new(220, 38, 38);

    private static readonly byte[] s_pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] s_pngIendChunk = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    [ThreadStatic]
    private static GlyphAtlas? t_labelAtlas;

    [ThreadStatic]
    private static GlyphCellScratch? t_cellScratch;

    private sealed class GlyphCellScratch
    {
        public readonly float[] Cov = new float[SheetCellH * (SheetCellW + 1)];
        public readonly float[] Area = new float[SheetCellH * (SheetCellW + 1)];
    }

    /// <summary>
    /// Renders a visual RGB24 PNG contact sheet for every classified glyph in <paramref name="cls"/>.
    /// </summary>
    public static byte[] RenderContactSheetPng(byte[] fontBytes, FontClassificationResult cls)
    {
        ArgumentNullException.ThrowIfNull(fontBytes);
        ArgumentNullException.ThrowIfNull(cls);

        byte[] sfnt = WoffDecoder.NormalizeToSfnt(fontBytes);
        var ttf = new TrueTypeFont(sfnt);

        var items = cls.Predictions.Values.ToArray();
        Array.Sort(items, static (a, b) => a.GlyphId.CompareTo(b.GlyphId));

        int rows = Math.Max(1, (items.Length + SheetCols - 1) / SheetCols);
        int width = SheetCols * SheetCellW;
        int height = SheetHeaderH + rows * SheetCellH;
        int rgbRowStride = width * 3;
        int totalRgbBytes = rgbRowStride * height;
        int filteredRowStride = rgbRowStride + 1;
        int totalFilteredBytes = filteredRowStride * height;

        float glyphScale = 36f / Math.Max(1, (int)ttf.UnitsPerEm);

        byte[] rgb = ArrayPool<byte>.Shared.Rent(totalRgbBytes);
        byte[] filtered = ArrayPool<byte>.Shared.Rent(totalFilteredBytes);
        try
        {
            FillBackgroundRgb24(rgb, width, height, s_bgColor);
            DrawCellBordersRgb24(rgb, rgbRowStride, items.Length);

            Parallel.For(0, items.Length, i =>
            {
                GlyphPrediction p = items[i];
                VectorPath glyphPath = ttf.GetGlyphPath(p.GlyphId);
                if (glyphPath.PointCount < 3) return;

                var xf = new Matrix3x2(glyphScale, 0f, 0f, -glyphScale, 22f, 60f);
                glyphPath.Transform(in xf);

                var contours = glyphPath.Flatten(0.25f);
                if (contours.Count == 0) return;

                int cellX = (i % SheetCols) * SheetCellW;
                int cellY = SheetHeaderH + (i / SheetCols) * SheetCellH;
                GlyphCellScratch scratch = t_cellScratch ??= new GlyphCellScratch();
                RasterizeCellGlyphRgb24(contours, scratch, rgb, rgbRowStride, cellX, cellY, s_textColor);
            });

            GlyphAtlas atlas = t_labelAtlas ??= new GlyphAtlas(512, 512);
            Span<char> headerBuf = stackalloc char[256];
            if (MemoryExtensions.TryWrite(
                headerBuf,
                $"Glacier.Pdf Glyph Sheet | {cls.ParsedFont.FamilyName} | Remapped={cls.HasRemappedCmap} | Glyphs={items.Length}",
                out int headerLen))
            {
                DrawTextRgb24(rgb, width, height, rgbRowStride, headerBuf[..headerLen], 14f, 26f, s_titleFont, s_textColor, atlas);
            }
            else
            {
                string header = $"Glacier.Pdf Glyph Sheet | {cls.ParsedFont.FamilyName} | Remapped={cls.HasRemappedCmap} | Glyphs={items.Length}";
                DrawTextRgb24(rgb, width, height, rgbRowStride, header, 14f, 26f, s_titleFont, s_textColor, atlas);
            }

            Span<char> labelBuf = stackalloc char[64];
            for (int i = 0; i < items.Length; i++)
            {
                GlyphPrediction p = items[i];
                float x = (i % SheetCols) * SheetCellW;
                float y = SheetHeaderH + (i / SheetCols) * SheetCellH;

                bool wroteCp = p.DeclaredCodePoint is int cp
                    ? MemoryExtensions.TryWrite(labelBuf, $"U+{cp:X4}", out int cpLen)
                    : MemoryExtensions.TryWrite(labelBuf, $"GID {p.GlyphId}", out cpLen);
                if (wroteCp)
                {
                    DrawTextRgb24(rgb, width, height, rgbRowStride, labelBuf[..cpLen], x + 8f, y + 18f, s_labelFont, s_mutedColor, atlas);
                }

                string decoded = string.IsNullOrEmpty(p.BestCharacter) ? "?" : p.BestCharacter;
                if (MemoryExtensions.TryWrite(labelBuf, $"-> {decoded}", out int charLen))
                {
                    DrawTextRgb24(rgb, width, height, rgbRowStride, labelBuf[..charLen], x + 64f, y + 54f, s_charFont, p.HasInconsistentPostName ? s_warnColor : s_accentColor, atlas);
                }

                int pct = (int)Math.Round(p.Confidence * 100.0);
                string mismatchSuffix = p.HasInconsistentPostName ? " [POST MISMATCH]" : string.Empty;
                if (MemoryExtensions.TryWrite(labelBuf, $"{pct}%{mismatchSuffix}", out int confLen))
                {
                    DrawTextRgb24(rgb, width, height, rgbRowStride, labelBuf[..confLen], x + 8f, y + 96f, s_labelFont, p.HasInconsistentPostName ? s_warnColor : s_mutedColor, atlas);
                }
            }

            return EncodeRgb24Png(rgb, filtered, width, height, rgbRowStride, filteredRowStride, totalFilteredBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(filtered);
            ArrayPool<byte>.Shared.Return(rgb);
        }
    }

    private static void FillBackgroundRgb24(byte[] rgb, int width, int height, Rgba32 bg)
    {
        int rowBytes = width * 3;
        int totalBytes = rowBytes * height;
        for (int i = 0; i < rowBytes; i += 3)
        {
            rgb[i] = bg.R;
            rgb[i + 1] = bg.G;
            rgb[i + 2] = bg.B;
        }

        int copied = rowBytes;
        while (copied < totalBytes)
        {
            int chunk = Math.Min(copied, totalBytes - copied);
            Buffer.BlockCopy(rgb, 0, rgb, copied, chunk);
            copied += chunk;
        }
    }

    private static void DrawCellBordersRgb24(byte[] rgb, int rgbRowStride, int itemCount)
    {
        const int innerW = SheetCellW - 4;
        const int innerH = SheetCellH - 4;
        Span<byte> horizSpan = stackalloc byte[innerW * 3];
        for (int x = 0; x < horizSpan.Length; x += 3)
        {
            horizSpan[x] = s_borderColor.R;
            horizSpan[x + 1] = s_borderColor.G;
            horizSpan[x + 2] = s_borderColor.B;
        }

        byte br = s_borderColor.R;
        byte bg = s_borderColor.G;
        byte bb = s_borderColor.B;

        for (int i = 0; i < itemCount; i++)
        {
            int bx = (i % SheetCols) * SheetCellW + 2;
            int by = SheetHeaderH + (i / SheetCols) * SheetCellH + 2;
            int bxBytes = bx * 3;

            int topOff = by * rgbRowStride + bxBytes;
            int botOff = (by + innerH - 1) * rgbRowStride + bxBytes;
            horizSpan.CopyTo(rgb.AsSpan(topOff, horizSpan.Length));
            horizSpan.CopyTo(rgb.AsSpan(botOff, horizSpan.Length));

            int rightOffDelta = (innerW - 1) * 3;
            for (int y = by + 1; y < by + innerH - 1; y++)
            {
                int leftOff = y * rgbRowStride + bxBytes;
                rgb[leftOff] = br;
                rgb[leftOff + 1] = bg;
                rgb[leftOff + 2] = bb;

                int rightOff = leftOff + rightOffDelta;
                rgb[rightOff] = br;
                rgb[rightOff + 1] = bg;
                rgb[rightOff + 2] = bb;
            }
        }
    }

    private static void RasterizeCellGlyphRgb24(
        List<List<PointF>> contours,
        GlyphCellScratch scratch,
        byte[] rgb,
        int rgbRowStride,
        int cellX,
        int cellY,
        Rgba32 color)
    {
        const int cellStride = SheetCellW + 1;
        const int minCellX = 3;
        const int maxCellX = SheetCellW - 4;
        const int minCellY = 3;
        const int maxCellY = SheetCellH - 4;

        float contourMinY = float.MaxValue;
        float contourMaxY = float.MinValue;
        for (int c = 0; c < contours.Count; c++)
        {
            List<PointF> contour = contours[c];
            for (int j = 0; j < contour.Count; j++)
            {
                float py = contour[j].Y;
                if (py < contourMinY) contourMinY = py;
                if (py > contourMaxY) contourMaxY = py;
            }
        }

        int rowStart = Math.Clamp((int)MathF.Floor(contourMinY), minCellY, maxCellY);
        int rowEnd = Math.Clamp((int)MathF.Floor(contourMaxY), minCellY, maxCellY);
        if (rowEnd < rowStart) return;

        int clearStart = rowStart * cellStride;
        int clearLen = (rowEnd - rowStart + 1) * cellStride;
        Array.Clear(scratch.Cov, clearStart, clearLen);
        Array.Clear(scratch.Area, clearStart, clearLen);

        for (int c = 0; c < contours.Count; c++)
        {
            List<PointF> contour = contours[c];
            int n = contour.Count;
            for (int i = 0; i < n; i++)
            {
                PointF p0 = contour[i];
                PointF p1 = contour[(i + 1) % n];

                float minY = MathF.Min(p0.Y, p1.Y);
                float maxY = MathF.Max(p0.Y, p1.Y);
                if (maxY <= minCellY || minY >= maxCellY + 1 || MathF.Abs(p1.Y - p0.Y) < 1e-5f) continue;

                int y0 = Math.Clamp((int)MathF.Floor(minY), rowStart, rowEnd);
                int y1 = Math.Clamp((int)MathF.Floor(maxY), rowStart, rowEnd);

                float dy = p1.Y - p0.Y;
                float dx = p1.X - p0.X;

                for (int y = y0; y <= y1; y++)
                {
                    float lineTop = y;
                    float lineBottom = y + 1f;
                    if (maxY <= lineTop || minY >= lineBottom) continue;

                    float cy0 = Math.Clamp(p0.Y, lineTop, lineBottom);
                    float cy1 = Math.Clamp(p1.Y, lineTop, lineBottom);
                    if (MathF.Abs(cy0 - cy1) < 1e-5f) continue;

                    float t0 = (cy0 - p0.Y) / dy;
                    float t1 = (cy1 - p0.Y) / dy;
                    float cx0 = p0.X + t0 * dx;
                    float cx1 = p0.X + t1 * dx;

                    int off = y * cellStride;
                    AnalyticalCoverage.AccumulateSegment(
                        scratch.Cov.AsSpan(off, cellStride),
                        scratch.Area.AsSpan(off, cellStride),
                        SheetCellW,
                        cx0, cy0 - lineTop, cx1, cy1 - lineTop);
                }
            }
        }

        for (int y = rowStart; y <= rowEnd; y++)
        {
            int off = y * cellStride;
            int dstRowBase = (cellY + y) * rgbRowStride + cellX * 3;
            float accum = 0f;
            for (int x = 0; x <= maxCellX; x++)
            {
                float cellArea = accum + scratch.Area[off + x];
                accum += scratch.Cov[off + x];
                if (x < minCellX) continue;

                float cov = Math.Clamp(MathF.Abs(cellArea), 0f, 1f);
                if (cov > (0.5f / 255f))
                {
                    int alpha = (int)(cov * 255f + 0.5f);
                    BlendPixelRgb24(rgb, dstRowBase + x * 3, color, alpha);
                }
            }
        }
    }

    private static void DrawTextRgb24(
        byte[] rgb,
        int width,
        int height,
        int rgbRowStride,
        ReadOnlySpan<char> text,
        float x,
        float y,
        Font font,
        Rgba32 color,
        GlyphAtlas atlas)
    {
        if (text.IsEmpty) return;

        TrueTypeFont? typeface = font.EffectiveTypeface;
        int atlasWidth = atlas.Width;
        float curX = x;

        for (int i = 0; i < text.Length; i++)
        {
            int codePoint = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])
                ? char.ConvertToUtf32(text[i++], text[i])
                : text[i];

            int glyphIdx = typeface?.GetGlyphIndex(codePoint) ?? 0;
            AtlasGlyph glyph = atlas.GetOrAdd(font, glyphIdx, 0f);

            if (glyph.Rect.Width > 0 && glyph.Rect.Height > 0)
            {
                int dstX = (int)MathF.Round(curX + glyph.BearingX);
                int dstY = (int)MathF.Round(y + glyph.BearingY);
                int gWidth = (int)glyph.Rect.Width;
                int gHeight = (int)glyph.Rect.Height;
                int srcX = (int)glyph.Rect.X;
                int srcY = (int)glyph.Rect.Y;

                int gxStart = Math.Max(0, -dstX);
                int gxEnd = Math.Min(gWidth, width - dstX);
                if (gxStart < gxEnd)
                {
                    ReadOnlySpan<byte> atlasPixels = atlas.Pixels;
                    for (int gy = 0; gy < gHeight; gy++)
                    {
                        int py = dstY + gy;
                        if ((uint)py >= (uint)height) continue;

                        int atlasRow = (srcY + gy) * atlasWidth + srcX;
                        int dstRow = py * rgbRowStride + dstX * 3;
                        for (int gx = gxStart; gx < gxEnd; gx++)
                        {
                            byte cov = atlasPixels[atlasRow + gx];
                            if (cov > 0)
                            {
                                BlendPixelRgb24(rgb, dstRow + gx * 3, color, cov);
                            }
                        }
                    }
                }
            }

            curX += glyph.Advance;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendPixelRgb24(byte[] rgb, int offset, Rgba32 src, int alpha)
    {
        if (alpha >= 255)
        {
            rgb[offset] = src.R;
            rgb[offset + 1] = src.G;
            rgb[offset + 2] = src.B;
            return;
        }

        int invA = 255 - alpha;
        rgb[offset] = (byte)((rgb[offset] * invA + src.R * alpha + 127) / 255);
        rgb[offset + 1] = (byte)((rgb[offset + 1] * invA + src.G * alpha + 127) / 255);
        rgb[offset + 2] = (byte)((rgb[offset + 2] * invA + src.B * alpha + 127) / 255);
    }

    private static byte[] EncodeRgb24Png(
        byte[] rgb,
        byte[] filtered,
        int width,
        int height,
        int rgbRowStride,
        int filteredRowStride,
        int totalFilteredBytes)
    {
        Parallel.For(0, height, y =>
        {
            int dstOff = y * filteredRowStride;
            filtered[dstOff] = 1;
            PngFilters.ApplyFilter(
                1,
                rgb.AsSpan(y * rgbRowStride, rgbRowStride),
                ReadOnlySpan<byte>.Empty,
                filtered.AsSpan(dstOff + 1, rgbRowStride),
                bytesPerPixel: 3);
        });

        using var ms = new MemoryStream(131_072);
        ms.Write(s_pngSignature);

        Span<byte> ihdrChunk = stackalloc byte[4 + 4 + 13 + 4];
        BinaryPrimitives.WriteInt32BigEndian(ihdrChunk[..4], 13);
        ihdrChunk[4] = (byte)'I';
        ihdrChunk[5] = (byte)'H';
        ihdrChunk[6] = (byte)'D';
        ihdrChunk[7] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(ihdrChunk.Slice(8, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdrChunk.Slice(12, 4), height);
        ihdrChunk[16] = 8;
        ihdrChunk[17] = 2; // RGB24
        ihdrChunk[18] = 0;
        ihdrChunk[19] = 0;
        ihdrChunk[20] = 0;
        uint ihdrCrc = PngEncoder.ComputeCrc(ihdrChunk.Slice(4, 17));
        BinaryPrimitives.WriteUInt32BigEndian(ihdrChunk.Slice(21, 4), ihdrCrc);
        ms.Write(ihdrChunk);

        Span<byte> idatHeader = [0, 0, 0, 0, (byte)'I', (byte)'D', (byte)'A', (byte)'T'];
        ms.Write(idatHeader);
        int idatDataStart = (int)ms.Position;

        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(filtered, 0, totalFilteredBytes);
        }

        int idatEnd = (int)ms.Position;
        int idatLen = idatEnd - idatDataStart;
        byte[] backing = ms.GetBuffer();
        BinaryPrimitives.WriteInt32BigEndian(backing.AsSpan(idatDataStart - 8, 4), idatLen);
        uint idatCrc = PngEncoder.ComputeCrc(backing.AsSpan(idatDataStart - 4, 4 + idatLen));

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, idatCrc);
        ms.Write(crcBytes);

        ms.Write(s_pngIendChunk);
        return ms.ToArray();
    }
}
