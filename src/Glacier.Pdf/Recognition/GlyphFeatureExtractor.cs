namespace Glacier.Pdf.Recognition;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Glacier.Graphics;
using Glacier.Graphics.Raster;
using Glacier.Graphics.Text;
using Glacier.Graphics.Vector;
using Glacier.Pdf.Fonts;
using Glacier.Vector.Compute;

/// <summary>
/// Extracts normalized bitmap, distance-transform, HOG, topological, and outline features from glyph outlines
/// using pure-managed <c>Glacier.Graphics</c> rasterization, thread-local scratch buffers, and SIMD intrinsics.
/// </summary>
public static class GlyphFeatureExtractor
{
    private const float ReferenceEmSize = 100f;
    private const float CanonicalCapHeightPx = 26f;
    private const float CanonicalBaselineY = 35f;

    [ThreadStatic]
    private static ExtractionScratch? t_scratch;

    private static ExtractionScratch GetScratch() => t_scratch ??= new ExtractionScratch();

    /// <summary>
    /// Calibrates cap height, x-height, and monospace characteristics across a font's glyphs.
    /// </summary>
    public static FontMetricCalibration CalibrateFont(TrueTypeFont ttf, ParsedFont? parsed, IEnumerable<ushort> glyphIds)
    {
        var heights = new List<float>();
        var baselineHeights = new List<float>();
        var advances = new List<float>();

        float emScale = ReferenceEmSize / Math.Max(1, (int)ttf.UnitsPerEm);
        ushort[] gidArray = glyphIds.Distinct().Where(static g => g != 0).Take(400).ToArray();

        for (int i = 0; i < gidArray.Length; i++)
        {
            ushort gid = gidArray[i];
            float adv = ttf.GetAdvanceWidth(gid) * emScale;
            if (adv > 1f)
            {
                advances.Add(adv);
            }

            VectorPath path = ttf.GetGlyphPath(gid);
            if (path.PointCount < 3) continue;

            RectF bounds = path.ComputeBounds();
            float w = bounds.Width * emScale;
            float hBox = bounds.Height * emScale;
            if (w <= 0.5f && hBox <= 0.5f) continue;

            float h = bounds.Bottom * emScale;
            float bottomBelow = -bounds.Top * emScale;
            if (h > 10f && h < 120f)
            {
                heights.Add(h);
                if (MathF.Abs(bottomBelow) <= 6f && h <= 82f)
                {
                    baselineHeights.Add(h);
                }
            }
        }

        float capHeight = 0f;
        if (parsed is not null && parsed.CapHeight > 0 && parsed.UnitsPerEm > 0)
        {
            float os2Cap = ReferenceEmSize * parsed.CapHeight / parsed.UnitsPerEm;
            if (os2Cap is >= 40f and <= 95f)
            {
                capHeight = os2Cap;
            }
        }

        if (capHeight <= 0f)
        {
            var source = baselineHeights.Count >= 10 ? baselineHeights : heights;
            if (source.Count > 0)
            {
                source.Sort();
                int idx = Math.Clamp((int)(source.Count * 0.80f), 0, source.Count - 1);
                capHeight = source[idx];
            }
            else
            {
                capHeight = 70f;
            }
        }

        float xHeight = capHeight * 0.72f;
        if (parsed is not null && parsed.XHeight > 0 && parsed.UnitsPerEm > 0)
        {
            float os2X = ReferenceEmSize * parsed.XHeight / parsed.UnitsPerEm;
            if (os2X is >= 25f and <= 80f)
            {
                xHeight = os2X;
            }
        }

        float medianAdv = 60f;
        bool isMonospaced = false;
        if (advances.Count >= 5)
        {
            advances.Sort();
            medianAdv = advances[advances.Count / 2];
            int matching = advances.Count(a => MathF.Abs(a - medianAdv) <= medianAdv * 0.04f);
            isMonospaced = matching >= advances.Count * 0.85f;
        }

        return new FontMetricCalibration(capHeight, xHeight, medianAdv, isMonospaced, HasSerifs: false);
    }

    /// <summary>
    /// Extracts a <see cref="GlyphSignature"/> for a single glyph ID using pure-managed <c>Glacier.Graphics</c> rasterization.
    /// </summary>
    public static GlyphSignature Extract(
        TrueTypeFont ttf,
        ushort glyphId,
        FontMetricCalibration calibration,
        string character = "",
        string sourceFontFamily = "",
        bool extractPathSamples = false)
    {
        float emScale = ReferenceEmSize / Math.Max(1, (int)ttf.UnitsPerEm);
        float advanceWidth = ttf.GetAdvanceWidth(glyphId) * emScale;
        float advanceRatio = calibration.MedianAdvance > 1f ? advanceWidth / calibration.MedianAdvance : 1f;

        VectorPath path = ttf.GetGlyphPath(glyphId);
        if (path.PointCount < 3)
        {
            return BlankSignature(character, glyphId, sourceFontFamily, calibration.IsMonospaced, advanceRatio);
        }

        RectF rawBounds = path.ComputeBounds();
        float emWidth = rawBounds.Width * emScale;
        float emHeight = rawBounds.Height * emScale;
        if (emWidth < 0.2f || emHeight < 0.2f)
        {
            return BlankSignature(character, glyphId, sourceFontFamily, calibration.IsMonospaced, advanceRatio);
        }

        const int N = GlyphSignature.GridSize;
        float scale = CanonicalCapHeightPx / Math.Max(20f, calibration.CapHeight);
        const float maxWidthPx = N - 6f;
        float horizScale = emWidth * scale > maxWidthPx ? maxWidthPx / emWidth : scale;
        float effectiveScale = Math.Min(scale, horizScale);
        float designScale = effectiveScale * emScale;

        ExtractionScratch scratch = GetScratch();
        float[] rawInk48 = RasterizeToGrid48(scratch, path, rawBounds, designScale, out var flattenedContours);

        float inkSum = 0f;
        ushort[] fgBuf = scratch.FgIndices;
        int fgCount = 0;
        for (int i = 0; i < rawInk48.Length; i++)
        {
            float v = rawInk48[i];
            inkSum += v;
            if (v > 0.30f)
            {
                fgBuf[fgCount++] = (ushort)i;
            }
        }

        if (inkSum < 0.5f)
        {
            return BlankSignature(character, glyphId, sourceFontFamily, calibration.IsMonospaced, advanceRatio);
        }

        ushort[] fgIndices = new ushort[fgCount];
        Array.Copy(fgBuf, fgIndices, fgCount);

        float[] tight24 = [];
        float[] pathSamples = [];
        int contourCount = 0;
        if (extractPathSamples)
        {
            (pathSamples, contourCount) = SampleContoursNormalized(flattenedContours);
            tight24 = RasterizeToTightGrid24(scratch, ttf.GetGlyphPath(glyphId), rawBounds);
            NormalizeInPlace(tight24);
        }

        float[] blurred48 = SeparableBlurAndNormalize(scratch, rawInk48, N);
        float[] dist48 = ComputeDistanceTransform(rawInk48, N);
        float[] hog128 = ComputeHog(rawInk48, N);
        var (projX, projY) = ComputeProjections(rawInk48, N);
        int holes = CountHoles(scratch, rawInk48, N);
        int components = CountForegroundComponents(scratch, rawInk48, N);

        float cap = Math.Max(20f, calibration.CapHeight);
        float emTop = rawBounds.Bottom * emScale;
        float emBottom = -rawBounds.Top * emScale;

        return new GlyphSignature
        {
            Character = character,
            GlyphId = glyphId,
            SourceFontFamily = sourceFontFamily,
            IsBlank = false,
            SourceIsMonospaced = calibration.IsMonospaced,
            RawInk48 = rawInk48,
            ForegroundIndices48 = fgIndices,
            BlurredNorm48 = blurred48,
            DistTransform48 = dist48,
            TightNorm24 = tight24,
            Hog128 = hog128,
            ProjX48 = projX,
            ProjY48 = projY,
            HoleCount = holes,
            ComponentCount = components,
            ContourCount = contourCount,
            RelTop = emTop / cap,
            RelBottom = emBottom / cap,
            RelHeight = emHeight / cap,
            RelWidth = emWidth / cap,
            AspectRatio = emWidth / MathF.Max(1f, emHeight),
            InkDensity = inkSum / (N * N),
            AdvanceRatio = advanceRatio,
            PathSamplePoints = pathSamples,
        };
    }

    private static GlyphSignature BlankSignature(string character, ushort glyphId, string family, bool mono, float advRatio) =>
        new()
        {
            Character = character,
            GlyphId = glyphId,
            SourceFontFamily = family,
            IsBlank = true,
            SourceIsMonospaced = mono,
            AdvanceRatio = advRatio,
        };

    private static float[] RasterizeToGrid48(
        ExtractionScratch scratch,
        VectorPath path,
        in RectF rawBounds,
        float designScale,
        out List<List<PointF>> contours)
    {
        const int size = GlyphSignature.GridSize;
        float midX = (rawBounds.Left + rawBounds.Right) * 0.5f;
        float tx = size * 0.5f - midX * designScale;

        var xf = new Matrix3x2(designScale, 0f, 0f, -designScale, tx, CanonicalBaselineY);
        path.Transform(in xf);

        contours = path.Flatten(0.25f);
        return RasterizeContours(contours, size, scratch.Cov48, scratch.Area48);
    }

    private static float[] RasterizeToTightGrid24(
        ExtractionScratch scratch,
        VectorPath path,
        in RectF rawBounds)
    {
        const int size = GlyphSignature.TightSize;
        const float avail = size - 4f;
        float scale = avail / MathF.Max(rawBounds.Width, rawBounds.Height);
        float midX = (rawBounds.Left + rawBounds.Right) * 0.5f;
        float midY = (rawBounds.Top + rawBounds.Bottom) * 0.5f;

        float tx = size * 0.5f - midX * scale;
        float ty = size * 0.5f + midY * scale;

        var xf = new Matrix3x2(scale, 0f, 0f, -scale, tx, ty);
        path.Transform(in xf);

        var contours = path.Flatten(0.25f);
        return RasterizeContours(contours, size, scratch.Cov24, scratch.Area24);
    }

    private static float[] RasterizeContours(
        List<List<PointF>> contours,
        int size,
        float[] covAll,
        float[] areaAll)
    {
        int stride = size + 1;
        Array.Clear(covAll, 0, size * stride);
        Array.Clear(areaAll, 0, size * stride);

        int globalMinY = size;
        int globalMaxY = -1;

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
                if (maxY <= 0f || minY >= size || MathF.Abs(p1.Y - p0.Y) < 1e-5f) continue;

                int y0 = Math.Clamp((int)MathF.Floor(minY), 0, size - 1);
                int y1 = Math.Clamp((int)MathF.Floor(maxY), 0, size - 1);
                if (y0 < globalMinY) globalMinY = y0;
                if (y1 > globalMaxY) globalMaxY = y1;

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

                    int rowOff = y * stride;
                    AnalyticalCoverage.AccumulateSegment(
                        covAll.AsSpan(rowOff, stride),
                        areaAll.AsSpan(rowOff, stride),
                        size,
                        cx0, cy0 - lineTop, cx1, cy1 - lineTop);
                }
            }
        }

        float[] pixels = new float[size * size];
        if (globalMaxY < globalMinY) return pixels;

        for (int y = globalMinY; y <= globalMaxY; y++)
        {
            int rowOff = y * stride;
            int outOff = y * size;
            float accum = 0f;
            for (int x = 0; x < size; x++)
            {
                float cellArea = accum + areaAll[rowOff + x];
                accum += covAll[rowOff + x];
                pixels[outOff + x] = Math.Clamp(MathF.Abs(cellArea), 0f, 1f);
            }
        }

        return pixels;
    }

    private static (float[] points, int contourCount) SampleContoursNormalized(List<List<PointF>> screenContours)
    {
        const int sampleCount = 32;
        if (screenContours.Count == 0) return ([], 0);

        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        float totalLen = 0f;
        int contourCount = 0;

        for (int c = 0; c < screenContours.Count; c++)
        {
            var ptsList = screenContours[c];
            if (ptsList.Count < 2) continue;
            float cLen = 0f;
            for (int i = 0; i < ptsList.Count; i++)
            {
                PointF p = ptsList[i];
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
                if (i > 0)
                {
                    PointF prev = ptsList[i - 1];
                    float dx = p.X - prev.X;
                    float dy = p.Y - prev.Y;
                    cLen += MathF.Sqrt(dx * dx + dy * dy);
                }
            }
            if (cLen > 0.1f)
            {
                contourCount++;
                totalLen += cLen;
            }
        }

        if (totalLen <= 0.1f) return ([], 0);

        float[] pts = new float[sampleCount * 2];
        float invW = 1f / MathF.Max(1f, maxX - minX);
        float invH = 1f / MathF.Max(1f, maxY - minY);
        int written = 0;

        for (int c = 0; c < screenContours.Count && written < sampleCount; c++)
        {
            var ptsList = screenContours[c];
            if (ptsList.Count < 2) continue;
            float cLen = 0f;
            for (int i = 1; i < ptsList.Count; i++)
            {
                float dx = ptsList[i].X - ptsList[i - 1].X;
                float dy = ptsList[i].Y - ptsList[i - 1].Y;
                cLen += MathF.Sqrt(dx * dx + dy * dy);
            }
            if (cLen <= 0.1f) continue;

            int quota = Math.Max(1, (int)MathF.Round(sampleCount * (cLen / totalLen)));
            for (int q = 0; q < quota && written < sampleCount; q++)
            {
                float targetDist = quota == 1 ? cLen * 0.5f : cLen * q / (quota - 1f);
                float acc = 0f;
                PointF chosen = ptsList[0];
                for (int i = 1; i < ptsList.Count; i++)
                {
                    float dx = ptsList[i].X - ptsList[i - 1].X;
                    float dy = ptsList[i].Y - ptsList[i - 1].Y;
                    float seg = MathF.Sqrt(dx * dx + dy * dy);
                    if (acc + seg >= targetDist && seg > 1e-5f)
                    {
                        float t = (targetDist - acc) / seg;
                        chosen = new PointF(
                            ptsList[i - 1].X + t * (ptsList[i].X - ptsList[i - 1].X),
                            ptsList[i - 1].Y + t * (ptsList[i].Y - ptsList[i - 1].Y));
                        break;
                    }
                    acc += seg;
                }

                pts[written * 2] = (chosen.X - minX) * invW;
                pts[written * 2 + 1] = (chosen.Y - minY) * invH;
                written++;
            }
        }

        return (pts, contourCount);
    }

    private static unsafe float[] SeparableBlurAndNormalize(ExtractionScratch scratch, float[] grid, int n)
    {
        float[] horiz = scratch.BlurTemp;
        float[] blurred = new float[n * n];

        for (int y = 0; y < n; y++)
        {
            int row = y * n;
            horiz[row] = (2f * grid[row] + grid[row + 1]) * (1f / 3f);
            for (int x = 1; x < n - 1; x++)
            {
                horiz[row + x] = (grid[row + x - 1] + 2f * grid[row + x] + grid[row + x + 1]) * 0.25f;
            }
            horiz[row + n - 1] = (grid[row + n - 2] + 2f * grid[row + n - 1]) * (1f / 3f);
        }

        fixed (float* pH = horiz)
        fixed (float* pOut = blurred)
        {
            for (int y = 0; y < n; y++)
            {
                float* rCur = pH + y * n;
                float* rDst = pOut + y * n;
                if (y == 0)
                {
                    Combine2RowsSimd(rCur, pH + n, rDst, n, 2f / 3f, 1f / 3f);
                }
                else if (y == n - 1)
                {
                    Combine2RowsSimd(rCur, pH + (n - 2) * n, rDst, n, 2f / 3f, 1f / 3f);
                }
                else
                {
                    Combine3RowsSimd(pH + (y - 1) * n, rCur, pH + (y + 1) * n, rDst, n);
                }
            }
        }

        NormalizeInPlace(blurred);
        return blurred;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Combine2RowsSimd(float* a, float* b, float* dst, int len, float wa, float wb)
    {
        int i = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            var va = Vector512.Create(wa);
            var vb = Vector512.Create(wb);
            for (; i <= len - 16; i += 16)
            {
                var r = Vector512.Add(Vector512.Multiply(Vector512.Load(a + i), va), Vector512.Multiply(Vector512.Load(b + i), vb));
                r.Store(dst + i);
            }
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            var va = Vector256.Create(wa);
            var vb = Vector256.Create(wb);
            for (; i <= len - 8; i += 8)
            {
                var r = Vector256.Add(Vector256.Multiply(Vector256.Load(a + i), va), Vector256.Multiply(Vector256.Load(b + i), vb));
                r.Store(dst + i);
            }
        }
        for (; i < len; i++) dst[i] = a[i] * wa + b[i] * wb;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Combine3RowsSimd(float* prev, float* cur, float* next, float* dst, int len)
    {
        int i = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            var vQuarter = Vector512.Create(0.25f);
            var vTwo = Vector512.Create(2f);
            for (; i <= len - 16; i += 16)
            {
                var sum = Vector512.Add(Vector512.Load(prev + i), Vector512.Load(next + i));
                sum = Vector512.Add(sum, Vector512.Multiply(Vector512.Load(cur + i), vTwo));
                Vector512.Multiply(sum, vQuarter).Store(dst + i);
            }
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            var vQuarter = Vector256.Create(0.25f);
            var vTwo = Vector256.Create(2f);
            for (; i <= len - 8; i += 8)
            {
                var sum = Vector256.Add(Vector256.Load(prev + i), Vector256.Load(next + i));
                sum = Vector256.Add(sum, Vector256.Multiply(Vector256.Load(cur + i), vTwo));
                Vector256.Multiply(sum, vQuarter).Store(dst + i);
            }
        }
        for (; i < len; i++) dst[i] = (prev[i] + 2f * cur[i] + next[i]) * 0.25f;
    }

    private static unsafe void NormalizeInPlace(float[] v)
    {
        float sumSq = DistanceKernels.DotProduct(v, v);
        if (sumSq < 1e-12f) return;

        float invNorm = 1f / MathF.Sqrt(sumSq);
        int len = v.Length;
        int i = 0;

        fixed (float* p = v)
        {
            if (Vector512.IsHardwareAccelerated && len >= 16)
            {
                var vScale = Vector512.Create(invNorm);
                for (; i <= len - 16; i += 16)
                {
                    Vector512.Multiply(Vector512.Load(p + i), vScale).Store(p + i);
                }
            }
            else if (Vector256.IsHardwareAccelerated && len >= 8)
            {
                var vScale = Vector256.Create(invNorm);
                for (; i <= len - 8; i += 8)
                {
                    Vector256.Multiply(Vector256.Load(p + i), vScale).Store(p + i);
                }
            }

            for (; i < len; i++) p[i] *= invNorm;
        }
    }

    private static float[] ComputeDistanceTransform(float[] grid, int n)
    {
        const float inf = 1e4f;
        float[] d = new float[n * n];
        for (int i = 0; i < d.Length; i++)
        {
            d[i] = grid[i] > 0.25f ? 0f : inf;
        }

        for (int y = 0; y < n; y++)
        {
            int row = y * n;
            for (int x = 0; x < n; x++)
            {
                int idx = row + x;
                float best = d[idx];
                if (x > 0) best = MathF.Min(best, d[idx - 1] + 1f);
                if (y > 0) best = MathF.Min(best, d[idx - n] + 1f);
                if (x > 0 && y > 0) best = MathF.Min(best, d[idx - n - 1] + 1.414f);
                if (x < n - 1 && y > 0) best = MathF.Min(best, d[idx - n + 1] + 1.414f);
                d[idx] = best;
            }
        }

        for (int y = n - 1; y >= 0; y--)
        {
            int row = y * n;
            for (int x = n - 1; x >= 0; x--)
            {
                int idx = row + x;
                float best = d[idx];
                if (x < n - 1) best = MathF.Min(best, d[idx + 1] + 1f);
                if (y < n - 1) best = MathF.Min(best, d[idx + n] + 1f);
                if (x < n - 1 && y < n - 1) best = MathF.Min(best, d[idx + n + 1] + 1.414f);
                if (x > 0 && y < n - 1) best = MathF.Min(best, d[idx + n - 1] + 1.414f);
                d[idx] = best;
            }
        }

        return d;
    }

    private static float[] ComputeHog(float[] grid, int n)
    {
        const int cells = 4;
        const int bins = 8;
        int cellSize = n / cells;
        float[] hog = new float[cells * cells * bins];
        const float invPiTimesBins = bins / MathF.PI;

        for (int y = 1; y < n - 1; y++)
        {
            int cy = Math.Min(cells - 1, y / cellSize);
            int row = y * n;
            for (int x = 1; x < n - 1; x++)
            {
                float gx = grid[row + x + 1] - grid[row + x - 1];
                float gy = grid[row + n + x] - grid[row - n + x];
                float mag = MathF.Sqrt(gx * gx + gy * gy);
                if (mag < 1e-4f) continue;

                float angle = MathF.Atan2(gy, gx);
                if (angle < 0) angle += MathF.PI;
                float binF = angle * invPiTimesBins;
                int b0 = ((int)binF) & 7;
                int b1 = (b0 + 1) & 7;
                float frac = binF - MathF.Floor(binF);

                int cx = Math.Min(cells - 1, x / cellSize);
                int baseIdx = (cy * cells + cx) * bins;
                hog[baseIdx + b0] += mag * (1f - frac);
                hog[baseIdx + b1] += mag * frac;
            }
        }

        NormalizeInPlace(hog);
        return hog;
    }

    private static (float[] projX, float[] projY) ComputeProjections(float[] grid, int n)
    {
        float[] px = new float[n];
        float[] py = new float[n];
        for (int y = 0; y < n; y++)
        {
            int row = y * n;
            float rowSum = 0f;
            for (int x = 0; x < n; x++)
            {
                float v = grid[row + x];
                px[x] += v;
                rowSum += v;
            }
            py[y] = rowSum;
        }
        NormalizeInPlace(px);
        NormalizeInPlace(py);
        return (px, py);
    }

    private static int CountHoles(ExtractionScratch scratch, float[] grid, int n)
    {
        int p = n + 2;
        bool[] visited = scratch.Visited50;
        Array.Clear(visited, 0, p * p);
        int[] queue = scratch.BfsQueue;

        bool IsBackground(int px, int py)
        {
            if (px == 0 || py == 0 || px == p - 1 || py == p - 1) return true;
            return grid[(py - 1) * n + (px - 1)] <= 0.25f;
        }

        int FloodCount(int startX, int startY)
        {
            int head = 0, tail = 0;
            int startIdx = startY * p + startX;
            visited[startIdx] = true;
            queue[tail++] = startIdx;

            while (head < tail)
            {
                int cur = queue[head++];
                int cx = cur % p;
                int cy = cur / p;

                if (cx > 0)
                {
                    int idx = cur - 1;
                    if (!visited[idx] && IsBackground(cx - 1, cy)) { visited[idx] = true; queue[tail++] = idx; }
                }
                if (cx < p - 1)
                {
                    int idx = cur + 1;
                    if (!visited[idx] && IsBackground(cx + 1, cy)) { visited[idx] = true; queue[tail++] = idx; }
                }
                if (cy > 0)
                {
                    int idx = cur - p;
                    if (!visited[idx] && IsBackground(cx, cy - 1)) { visited[idx] = true; queue[tail++] = idx; }
                }
                if (cy < p - 1)
                {
                    int idx = cur + p;
                    if (!visited[idx] && IsBackground(cx, cy + 1)) { visited[idx] = true; queue[tail++] = idx; }
                }
            }

            return tail;
        }

        FloodCount(0, 0);

        int holes = 0;
        for (int py = 1; py < p - 1; py++)
        {
            int row = py * p;
            for (int px = 1; px < p - 1; px++)
            {
                int idx = row + px;
                if (!visited[idx] && IsBackground(px, py))
                {
                    if (FloodCount(px, py) >= 3) holes++;
                }
            }
        }

        return holes;
    }

    private static int CountForegroundComponents(ExtractionScratch scratch, float[] grid, int n)
    {
        bool[] visited = scratch.Visited48;
        Array.Clear(visited, 0, n * n);
        int[] queue = scratch.BfsQueue;
        int components = 0;

        for (int y = 0; y < n; y++)
        {
            int row = y * n;
            for (int x = 0; x < n; x++)
            {
                int start = row + x;
                if (visited[start] || grid[start] <= 0.25f) continue;

                int head = 0, tail = 0;
                visited[start] = true;
                queue[tail++] = start;

                while (head < tail)
                {
                    int cur = queue[head++];
                    int cx = cur % n;
                    int cy = cur / n;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = cy + dy;
                        if ((uint)ny >= (uint)n) continue;
                        int nRow = ny * n;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = cx + dx;
                            if ((uint)nx >= (uint)n) continue;
                            int nIdx = nRow + nx;
                            if (!visited[nIdx] && grid[nIdx] > 0.25f)
                            {
                                visited[nIdx] = true;
                                queue[tail++] = nIdx;
                            }
                        }
                    }
                }

                if (tail >= 2) components++;
            }
        }

        return components;
    }

    private sealed class ExtractionScratch
    {
        public readonly float[] Cov48 = new float[GlyphSignature.GridSize * (GlyphSignature.GridSize + 1)];
        public readonly float[] Area48 = new float[GlyphSignature.GridSize * (GlyphSignature.GridSize + 1)];
        public readonly float[] Cov24 = new float[GlyphSignature.TightSize * (GlyphSignature.TightSize + 1)];
        public readonly float[] Area24 = new float[GlyphSignature.TightSize * (GlyphSignature.TightSize + 1)];
        public readonly float[] BlurTemp = new float[GlyphSignature.GridSize * GlyphSignature.GridSize];
        public readonly bool[] Visited50 = new bool[(GlyphSignature.GridSize + 2) * (GlyphSignature.GridSize + 2)];
        public readonly bool[] Visited48 = new bool[GlyphSignature.GridSize * GlyphSignature.GridSize];
        public readonly int[] BfsQueue = new int[(GlyphSignature.GridSize + 2) * (GlyphSignature.GridSize + 2)];
        public readonly ushort[] FgIndices = new ushort[GlyphSignature.GridSize * GlyphSignature.GridSize];
    }
}
