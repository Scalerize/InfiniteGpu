namespace InfiniteGPU.Compute.Operators;

/// <summary>Partition a scaled image rectangle into bins, then pool pixels or bilinear samples.</summary>
public sealed record RoiPooling : PortableOperation
{
    public int Height { get; }
    public int Width { get; }
    public float Scale { get; }
    public int SamplingRatio { get; }
    public bool HalfPixel { get; }
    public bool Maximum { get; }
    public bool Interpolated => Kind == OperationKind.RoiAlign;

    private RoiPooling(OperationKind kind, int height, int width, float scale, int samplingRatio,
        bool halfPixel, bool maximum) : base(kind)
    {
        if (height <= 0 || width <= 0 || samplingRatio < 0 || !float.IsNormal(scale) || scale < 0)
            throw new InvalidDataException("Expected positive ROI dimensions and scale, and a nonnegative sampling ratio.");
        Height = height;
        Width = width;
        Scale = scale;
        SamplingRatio = samplingRatio;
        HalfPixel = halfPixel;
        Maximum = maximum;
    }

    /// <summary>Each row holds the batch and four coordinates. Both rounded end pixels are inclusive.</summary>
    public static RoiPooling Max(int height, int width, float scale = 1) =>
        new(OperationKind.MaxRoiPool, height, width, scale, 0, false, true);

    /// <summary>Batch indices are separate. A zero sampling ratio selects an adaptive grid.</summary>
    public static RoiPooling Align(int height = 1, int width = 1, float scale = 1, int samplingRatio = 0,
        bool halfPixel = true, bool maximum = false) =>
        new(OperationKind.RoiAlign, height, width, scale, samplingRatio, halfPixel, maximum);

    public override bool Accepts(int inputs) => inputs == (Interpolated ? 3 : 2);
}
