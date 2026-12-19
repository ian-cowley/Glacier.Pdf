namespace Glacier.Pdf.Recognition;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Glacier.Graphics.Text;
using Glacier.Pdf.Fonts;
using Glacier.Tensor.Compute;
using Glacier.Tensor.Core;
using Glacier.Vector.Compute;

/// <summary>
/// Ranked visual recognition candidate for a glyph.
/// </summary>
public sealed record GlyphCandidate(string Character, double Score, string MatchedFont);

/// <summary>
/// Full visual and metadata classification record for a single glyph ID inside a font.
/// </summary>
public sealed class GlyphPrediction
{
    public ushort GlyphId { get; init; }
    public int? DeclaredCodePoint { get; init; }
    public string? DeclaredPostName { get; init; }
    public bool IsBlank { get; init; }
    public bool IsExactReferenceMatch { get; set; }
    public bool HasInconsistentPostName { get; set; }
    public string BestCharacter { get; set; } = string.Empty;
    public double Confidence { get; set; }
    public List<GlyphCandidate> TopCandidates { get; } = [];
}

/// <summary>
/// Result of classifying all relevant glyphs in a font and evaluating <c>cmap</c>/<c>post</c> integrity.
/// </summary>
public sealed class FontClassificationResult
{
    public required ParsedFont ParsedFont { get; init; }
    public required FontMetricCalibration Calibration { get; init; }
    public Dictionary<ushort, GlyphPrediction> Predictions { get; } = [];
    public bool HasRemappedCmap { get; set; }
    public double PuaRatio { get; set; }
    public double MismatchRatio { get; set; }
    public int InconsistentPostNameCount { get; set; }
    public bool UsedExactReference { get; set; }

    public string GetResolvedText(ushort glyphId)
    {
        if (Predictions.TryGetValue(glyphId, out var pred) && !string.IsNullOrEmpty(pred.BestCharacter))
        {
            return pred.BestCharacter;
        }

        if (ParsedFont.GetPrimaryCodePoint(glyphId) is int cp)
        {
            return char.ConvertFromUtf32(cp);
        }

        return string.Empty;
    }
}

/// <summary>
/// Classifies glyphs visually against a <see cref="ReferenceFontBank"/> using pure-managed
/// <c>Glacier.Graphics</c> feature extraction, <c>Glacier.Tensor</c> batched AVX-512 GEMM scoring,
/// coarse-to-fine pruning, <c>Glacier.Vector</c> SIMD shift-NCC, and verification-gated <c>post</c> hint fusion.
/// </summary>
public static unsafe class GlyphClassifier
{
    private const int FineCandidateTopK = 64;

    public static FontClassificationResult ClassifyFont(
        byte[] fontBytes,
        ReferenceFontBank? bank = null,
        IEnumerable<ushort>? additionalGlyphIds = null)
    {
        byte[] sfnt = WoffDecoder.NormalizeToSfnt(fontBytes);
        ParsedFont parsed = SfntFontParser.Parse(sfnt);
        ReferenceFontBank effectiveBank = bank ?? ReferenceFontBank.Default;
        bool hasExactRef = effectiveBank.ExactTemplates.Count > 0;

        var targetGids = new HashSet<ushort>();
        if (additionalGlyphIds is not null)
        {
            foreach (ushort g in additionalGlyphIds)
            {
                if (g != 0) targetGids.Add(g);
            }
        }

        if (parsed.GlyphIdToCodePoints.Count <= 400)
        {
            foreach (ushort g in parsed.GlyphIdToCodePoints.Keys)
            {
                if (g != 0) targetGids.Add(g);
            }
        }
        else
        {
            int extraSamples = 0;
            foreach (var (gid, cps) in parsed.GlyphIdToCodePoints)
            {
                if (gid == 0) continue;
                bool relevant = cps.Any(static cp =>
                    IsPrivateUseCodePoint(cp) ||
                    ReferenceFontBank.KnownCharacterSet.Contains(char.ConvertFromUtf32(cp)));

                if (relevant)
                {
                    targetGids.Add(gid);
                }
                else if (extraSamples < 48)
                {
                    targetGids.Add(gid);
                    extraSamples++;
                }
            }
        }

        if (targetGids.Count == 0 && parsed.NumGlyphs > 1)
        {
            int limit = Math.Min((int)parsed.NumGlyphs, 512);
            for (ushort g = 1; g < limit; g++)
            {
                targetGids.Add(g);
            }
        }

        ushort[] sortedGids = targetGids.Where(static g => g != 0).OrderBy(static g => g).ToArray();

        var ttf = new TrueTypeFont(sfnt);
        if (!ttf.HasGlyfTable)
        {
            throw new NotSupportedException("Font does not contain TrueType 'glyf' outlines.");
        }

        FontMetricCalibration calibration = GlyphFeatureExtractor.CalibrateFont(ttf, parsed, sortedGids);
        var extracted = new GlyphSignature[sortedGids.Length];

        if (sortedGids.Length < 16)
        {
            for (int i = 0; i < sortedGids.Length; i++)
            {
                extracted[i] = GlyphFeatureExtractor.Extract(
                    ttf, sortedGids[i], calibration,
                    sourceFontFamily: parsed.FamilyName,
                    extractPathSamples: hasExactRef);
            }
        }
        else
        {
            Parallel.For(0, sortedGids.Length, i =>
            {
                extracted[i] = GlyphFeatureExtractor.Extract(
                    ttf, sortedGids[i], calibration,
                    sourceFontFamily: parsed.FamilyName,
                    extractPathSamples: hasExactRef);
            });
        }

        var result = new FontClassificationResult
        {
            ParsedFont = parsed,
            Calibration = calibration,
            UsedExactReference = hasExactRef,
        };

        var pendingUnknowns = new List<(GlyphPrediction Pred, GlyphSignature Sig)>(sortedGids.Length);

        for (int i = 0; i < sortedGids.Length; i++)
        {
            ushort gid = sortedGids[i];
            GlyphSignature sig = extracted[i];
            int? declaredCp = parsed.GetPrimaryCodePoint(gid);
            parsed.GlyphNames.TryGetValue(gid, out string? postName);

            var pred = new GlyphPrediction
            {
                GlyphId = gid,
                DeclaredCodePoint = declaredCp,
                DeclaredPostName = postName,
                IsBlank = sig.IsBlank,
            };

            if (sig.IsBlank)
            {
                pred.BestCharacter = " ";
                pred.Confidence = 1.0;
                pred.TopCandidates.Add(new GlyphCandidate(" ", 1.0, "blank"));
                result.Predictions[gid] = pred;
                continue;
            }

            if (hasExactRef)
            {
                var exactMatch = TryMatchExactReference(sig, effectiveBank.ExactTemplates);
                if (exactMatch is not null)
                {
                    pred.IsExactReferenceMatch = true;
                    pred.TopCandidates.Add(exactMatch);
                    pred.BestCharacter = exactMatch.Character;
                    pred.Confidence = exactMatch.Score;
                    result.Predictions[gid] = pred;
                    continue;
                }
            }

            pendingUnknowns.Add((pred, sig));
            result.Predictions[gid] = pred;
        }

        if (pendingUnknowns.Count > 0 && effectiveBank.TemplateArray.Length > 0)
        {
            ClassifyUnknownsWithBatchedGemm(pendingUnknowns, effectiveBank);
        }

        int inconsistentPostCount = 0;
        foreach (var (pred, _) in pendingUnknowns)
        {
            if (!string.IsNullOrWhiteSpace(pred.DeclaredPostName) &&
                AdobeGlyphList.TryResolve(pred.DeclaredPostName, out string postChar) &&
                ReferenceFontBank.KnownCharacterSet.Contains(postChar))
            {
                double topVisual = pred.TopCandidates.Count > 0 ? pred.TopCandidates[0].Score : 0.0;
                int postIdx = pred.TopCandidates.FindIndex(c => c.Character == postChar);

                if (postIdx >= 0)
                {
                    GlyphCandidate postCandidate = pred.TopCandidates[postIdx];
                    if (postCandidate.Score >= 0.70 || postCandidate.Score >= topVisual - 0.12)
                    {
                        double boosted = Math.Min(1.0, postCandidate.Score + 0.04);
                        pred.TopCandidates[postIdx] = postCandidate with { Score = boosted };
                        pred.TopCandidates.Sort(static (a, b) => b.Score.CompareTo(a.Score));
                    }
                    else if (topVisual >= 0.65 && postCandidate.Score < 0.45)
                    {
                        pred.HasInconsistentPostName = true;
                        inconsistentPostCount++;
                    }
                }
                else if (topVisual >= 0.65)
                {
                    pred.HasInconsistentPostName = true;
                    inconsistentPostCount++;
                }
            }

            if (pred.TopCandidates.Count > 6)
            {
                pred.TopCandidates.RemoveRange(6, pred.TopCandidates.Count - 6);
            }

            if (pred.TopCandidates.Count > 0)
            {
                pred.BestCharacter = pred.TopCandidates[0].Character;
                pred.Confidence = pred.TopCandidates[0].Score;
            }
        }

        result.InconsistentPostNameCount = inconsistentPostCount;
        ResolveGlobalCollisions(result.Predictions);
        DetectCmapRemapping(result);
        return result;
    }

    private static void ClassifyUnknownsWithBatchedGemm(
        List<(GlyphPrediction Pred, GlyphSignature Sig)> pending,
        ReferenceFontBank bank)
    {
        int uCount = pending.Count;
        int tCount = bank.TemplateArray.Length;
        const int gridLen = GlyphSignature.GridSize * GlyphSignature.GridSize;
        const int hogLen = 128;
        const int projLen = GlyphSignature.GridSize * 2;

        using var unknownBlurred = new Tensor<float>(uCount, gridLen);
        using var unknownHog = new Tensor<float>(uCount, hogLen);
        using var unknownProj = new Tensor<float>(uCount, projLen);

        float* pUBlur = unknownBlurred.DataPointer;
        float* pUHog = unknownHog.DataPointer;
        float* pUProj = unknownProj.DataPointer;

        for (int u = 0; u < uCount; u++)
        {
            GlyphSignature sig = pending[u].Sig;
            sig.BlurredNorm48.AsSpan().CopyTo(new Span<float>(pUBlur + (long)u * gridLen, gridLen));
            sig.Hog128.AsSpan().CopyTo(new Span<float>(pUHog + (long)u * hogLen, hogLen));

            float* dstProj = pUProj + (long)u * projLen;
            sig.ProjX48.AsSpan().CopyTo(new Span<float>(dstProj, 48));
            sig.ProjY48.AsSpan().CopyTo(new Span<float>(dstProj + 48, 48));
        }

        using var nccCenterMat = new Tensor<float>(uCount, tCount);
        using var hogSimMat = new Tensor<float>(uCount, tCount);
        using var projSimMat = new Tensor<float>(uCount, tCount);

        GemmKernels.MatMul(unknownBlurred, bank.BlurredMatrix, nccCenterMat, transposeA: false, transposeB: true);
        GemmKernels.MatMul(unknownHog, bank.HogMatrix, hogSimMat, transposeA: false, transposeB: true);
        GemmKernels.MatMul(unknownProj, bank.ProjMatrix, projSimMat, transposeA: false, transposeB: true);

        float* pNccAll = nccCenterMat.DataPointer;
        float* pHogAll = hogSimMat.DataPointer;
        float* pProjAll = projSimMat.DataPointer;

        float[] relTops = bank.TmplRelTop;
        float[] relBots = bank.TmplRelBottom;
        float[] relHeights = bank.TmplRelHeight;
        float[] relWidths = bank.TmplRelWidth;
        int[] holes = bank.TmplHoles;
        int[] comps = bank.TmplComps;
        byte[] monos = bank.TmplMono;
        byte[] asciis = bank.TmplAscii;
        string[] chars = bank.TmplChars;
        string[] fonts = bank.TmplFonts;
        GlyphSignature[] tmpls = bank.TemplateArray;

        int kLimit = Math.Min(FineCandidateTopK, tCount);

        void ProcessGlyph(int u)
        {
            GlyphSignature unknown = pending[u].Sig;
            float uTop = unknown.RelTop;
            float uBot = unknown.RelBottom;
            float uHeight = unknown.RelHeight;
            float uWidth = unknown.RelWidth;
            int uHoles = unknown.HoleCount;
            int uComps = unknown.ComponentCount;
            byte uMono = unknown.SourceIsMonospaced ? (byte)1 : (byte)0;

            long rowOffset = (long)u * tCount;
            float* nccRow = pNccAll + rowOffset;
            float* hogRow = pHogAll + rowOffset;
            float* projRow = pProjAll + rowOffset;

            int* topIndices = stackalloc int[kLimit];
            float* topCoarse = stackalloc float[kLimit];
            float* topNonChamfer = stackalloc float[kLimit];
            int count = 0;
            int minPos = 0;
            float minVal = float.MaxValue;

            for (int t = 0; t < tCount; t++)
            {
                float dHeight = MathF.Abs(uHeight - relHeights[t]);
                float dTop = MathF.Abs(uTop - relTops[t]);
                if (dHeight > 0.55f && dTop > 0.55f) continue;

                float dBot = MathF.Abs(uBot - relBots[t]);
                float dWidth = MathF.Abs(uWidth - relWidths[t]);
                double metricSim = Math.Exp(-(dTop * 2.2f + dBot * 2.2f + dHeight * 1.6f + dWidth * 1.0f));

                int holeDiff = Math.Abs(uHoles - holes[t]);
                double topoScore = holeDiff switch
                {
                    0 => 0.05,
                    1 when uHoles == 2 && chars[t] == "0" => 0.01,
                    1 => -0.07,
                    _ => -0.14,
                };

                int tComps = comps[t];
                if (uComps == tComps) topoScore += 0.02;
                else if ((uComps == 1 && tComps >= 2) || (uComps >= 2 && tComps == 1)) topoScore -= 0.12;
                else topoScore -= 0.05;

                double styleBonus = uMono == monos[t] ? 0.015 : 0.0;
                double asciiPrior = asciis[t] != 0 ? 0.015 : 0.0;

                float nccC = Math.Clamp(nccRow[t], 0f, 1f);
                float hogS = Math.Max(0f, hogRow[t]);
                float projS = Math.Max(0f, projRow[t]);

                float partialOther = (float)(0.20 * hogS + 0.15 * metricSim + 0.06 * projS + topoScore + styleBonus + asciiPrior);
                float coarse = 0.26f * nccC + partialOther;

                if (count < kLimit)
                {
                    topIndices[count] = t;
                    topCoarse[count] = coarse;
                    topNonChamfer[count] = partialOther;
                    if (coarse < minVal)
                    {
                        minVal = coarse;
                        minPos = count;
                    }
                    count++;
                }
                else if (coarse > minVal)
                {
                    topIndices[minPos] = t;
                    topCoarse[minPos] = coarse;
                    topNonChamfer[minPos] = partialOther;
                    minVal = float.MaxValue;
                    for (int k = 0; k < kLimit; k++)
                    {
                        if (topCoarse[k] < minVal)
                        {
                            minVal = topCoarse[k];
                            minPos = k;
                        }
                    }
                }
            }

            var bestPerChar = new Dictionary<string, GlyphCandidate>(StringComparer.Ordinal);
            for (int k = 0; k < count; k++)
            {
                int t = topIndices[k];
                GlyphSignature tmpl = tmpls[t];
                double maxNcc = MaxShiftDot48(unknown.BlurredNorm48, tmpl.BlurredNorm48, Math.Clamp(nccRow[t], 0f, 1f));
                double chamfer = ComputeChamferSimilarity(unknown, tmpl);
                double score = Math.Clamp(0.26 * maxNcc + 0.23 * chamfer + topNonChamfer[k], 0.0, 1.0);

                string ch = chars[t];
                if (!bestPerChar.TryGetValue(ch, out var existing) || score > existing.Score)
                {
                    bestPerChar[ch] = new GlyphCandidate(ch, score, fonts[t]);
                }
            }

            var ordered = bestPerChar.Values.OrderByDescending(static c => c.Score).Take(12);
            pending[u].Pred.TopCandidates.AddRange(ordered);
        }

        if (uCount >= 8)
        {
            Parallel.For(0, uCount, ProcessGlyph);
        }
        else
        {
            for (int u = 0; u < uCount; u++) ProcessGlyph(u);
        }
    }

    private static GlyphCandidate? TryMatchExactReference(GlyphSignature unknown, IReadOnlyList<GlyphSignature> exactTemplates)
    {
        GlyphCandidate? best = null;
        foreach (GlyphSignature tmpl in exactTemplates)
        {
            if (MathF.Abs(unknown.RelHeight - tmpl.RelHeight) > 0.20f ||
                MathF.Abs(unknown.RelTop - tmpl.RelTop) > 0.20f)
            {
                continue;
            }

            double tightDot = DistanceKernels.DotProduct(unknown.TightNorm24, tmpl.TightNorm24);
            double blurDot = DistanceKernels.DotProduct(unknown.BlurredNorm48, tmpl.BlurredNorm48);
            double pathSim = ComputePathSimilarity(unknown.PathSamplePoints, tmpl.PathSamplePoints);
            double combined = 0.40 * blurDot + 0.35 * tightDot + 0.25 * pathSim;

            if (best is null || combined > best.Score)
            {
                best = new GlyphCandidate(tmpl.Character, Math.Min(1.0, combined), tmpl.SourceFontFamily);
            }
        }

        return best is not null && best.Score >= 0.965 ? best with { Score = 1.0 } : null;
    }

    private static void ResolveGlobalCollisions(Dictionary<ushort, GlyphPrediction> predictions)
    {
        var nonBlank = predictions.Values
            .Where(static p => !p.IsBlank && !p.IsExactReferenceMatch && p.TopCandidates.Count >= 2 && p.Confidence < 0.985)
            .ToList();

        for (int pass = 0; pass < 2; pass++)
        {
            var groups = nonBlank
                .GroupBy(static p => p.BestCharacter, StringComparer.Ordinal)
                .Where(static g => g.Count() > 1)
                .ToList();

            foreach (var group in groups)
            {
                var ordered = group.OrderByDescending(static p => p.Confidence).ToList();
                for (int i = 1; i < ordered.Count; i++)
                {
                    var challenger = ordered[i];
                    var alt = challenger.TopCandidates.FirstOrDefault(c =>
                        c.Character != challenger.BestCharacter &&
                        challenger.Confidence - c.Score <= 0.09);

                    if (alt is not null)
                    {
                        bool alreadyTakenStronger = nonBlank.Any(p =>
                            p.GlyphId != challenger.GlyphId &&
                            p.BestCharacter == alt.Character &&
                            p.Confidence > alt.Score + 0.03);

                        if (!alreadyTakenStronger)
                        {
                            challenger.BestCharacter = alt.Character;
                            challenger.Confidence = alt.Score;
                        }
                    }
                }
            }
        }
    }

    private static void DetectCmapRemapping(FontClassificationResult result)
    {
        int totalMapped = 0;
        int puaCount = 0;
        int mismatchCount = 0;

        foreach (var pred in result.Predictions.Values)
        {
            if (pred.IsBlank || pred.DeclaredCodePoint is null) continue;

            int cp = pred.DeclaredCodePoint.Value;
            if (IsPrivateUseCodePoint(cp))
            {
                totalMapped++;
                puaCount++;
                mismatchCount++;
                continue;
            }

            string declared = char.ConvertFromUtf32(cp);
            if (!ReferenceFontBank.KnownCharacterSet.Contains(declared)) continue;

            totalMapped++;
            if (!string.IsNullOrEmpty(pred.BestCharacter) &&
                !AreTypographicallyEquivalent(declared, pred.BestCharacter))
            {
                mismatchCount++;
            }
        }

        if (totalMapped == 0) return;

        result.PuaRatio = (double)puaCount / totalMapped;
        result.MismatchRatio = (double)mismatchCount / totalMapped;
        result.HasRemappedCmap = result.PuaRatio >= 0.15 || result.MismatchRatio >= 0.25 || result.InconsistentPostNameCount >= 3;
    }

    public static bool IsPrivateUseCodePoint(int cp) =>
        cp is (>= 0xE000 and <= 0xF8FF)
            or (>= 0xF0000 and <= 0xFFFFD)
            or (>= 0x100000 and <= 0x10FFFD);

    private static bool AreTypographicallyEquivalent(string a, string b)
    {
        if (a == b) return true;
        return (a, b) switch
        {
            ("-", "–") or ("–", "-") => true,
            ("-", "—") or ("—", "-") => true,
            ("'", "’") or ("’", "'") => true,
            ("'", "‘") or ("‘", "'") => true,
            ("\"", "“") or ("“", "\"") => true,
            ("\"", "”") or ("”", "\"") => true,
            ("\u00A0", " ") or (" ", "\u00A0") => true,
            _ => false,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double ComputeChamferSimilarity(GlyphSignature a, GlyphSignature b)
    {
        ushort[] idxA = a.ForegroundIndices48;
        ushort[] idxB = b.ForegroundIndices48;
        if (idxA.Length == 0 || idxB.Length == 0) return 0.0;

        ref float distB = ref MemoryMarshal.GetArrayDataReference(b.DistTransform48);
        double sumAB = 0;
        for (int i = 0; i < idxA.Length; i++)
        {
            sumAB += Unsafe.Add(ref distB, idxA[i]);
        }

        ref float distA = ref MemoryMarshal.GetArrayDataReference(a.DistTransform48);
        double sumBA = 0;
        for (int i = 0; i < idxB.Length; i++)
        {
            sumBA += Unsafe.Add(ref distA, idxB[i]);
        }

        double avgDist = 0.5 * (sumAB / idxA.Length + sumBA / idxB.Length);
        return Math.Exp(-avgDist / 1.85);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double MaxShiftDot48(float[] a, float[] b, double centerDot)
    {
        const int n = GlyphSignature.GridSize;
        const int total = n * n;
        if (a.Length != total || b.Length != total) return 0.0;

        double best = centerDot;
        ReadOnlySpan<float> sa = a;
        ReadOnlySpan<float> sb = b;

        double up = DistanceKernels.DotProduct(sa.Slice(n, total - n), sb.Slice(0, total - n));
        if (up > best) best = up;

        double down = DistanceKernels.DotProduct(sa.Slice(0, total - n), sb.Slice(n, total - n));
        if (down > best) best = down;

        double left = DistanceKernels.DotProduct(sa.Slice(1, total - 1), sb.Slice(0, total - 1));
        if (left > best) best = left;

        double right = DistanceKernels.DotProduct(sa.Slice(0, total - 1), sb.Slice(1, total - 1));
        if (right > best) best = right;

        return Math.Clamp(best, 0.0, 1.0);
    }

    private static double ComputePathSimilarity(float[] a, float[] b)
    {
        if (a.Length == 0 || a.Length != b.Length) return 0.0;

        double sq = 0;
        int n = a.Length / 2;
        for (int i = 0; i < n; i++)
        {
            double dx = a[i * 2] - b[i * 2];
            double dy = a[i * 2 + 1] - b[i * 2 + 1];
            sq += dx * dx + dy * dy;
        }
        double rmsd = Math.Sqrt(sq / n);
        return Math.Exp(-rmsd * 6.0);
    }
}
