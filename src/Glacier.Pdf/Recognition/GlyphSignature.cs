namespace Glacier.Pdf.Recognition;

/// <summary>
/// Font-level calibrated metrics used to project glyphs into a canonical normalized frame.
/// </summary>
public sealed record FontMetricCalibration(
    float CapHeight,
    float XHeight,
    float MedianAdvance,
    bool IsMonospaced,
    bool HasSerifs);

/// <summary>
/// Multi-feature visual and topological signature extracted for a single glyph outline.
/// </summary>
public sealed class GlyphSignature
{
    public const int GridSize = 48;
    public const int TightSize = 24;

    public string Character { get; init; } = string.Empty;
    public ushort GlyphId { get; init; }
    public string SourceFontFamily { get; init; } = string.Empty;
    public bool IsBlank { get; init; }
    public bool SourceIsMonospaced { get; init; }

    public float[] RawInk48 { get; init; } = [];
    public ushort[] ForegroundIndices48 { get; init; } = [];
    public float[] BlurredNorm48 { get; init; } = [];
    public float[] DistTransform48 { get; init; } = [];
    public float[] TightNorm24 { get; init; } = [];
    public float[] Hog128 { get; init; } = [];
    public float[] ProjX48 { get; init; } = [];
    public float[] ProjY48 { get; init; } = [];

    public int HoleCount { get; init; }
    public int ComponentCount { get; init; }
    public int ContourCount { get; init; }

    public float RelTop { get; init; }
    public float RelBottom { get; init; }
    public float RelHeight { get; init; }
    public float RelWidth { get; init; }
    public float AspectRatio { get; init; }
    public float InkDensity { get; init; }
    public float AdvanceRatio { get; init; }

    public float[] PathSamplePoints { get; init; } = [];
}
