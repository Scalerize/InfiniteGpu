namespace InfiniteGPU.Compute.Operators;

/// <summary>A signal stores its real and optional imaginary components in the trailing dimension.
/// The transform length may be inferred from the source or a live, one-dimensional window.</summary>
public sealed record SpectralTransform : PortableOperation
{
    public int Axis { get; }
    public int? Length { get; }
    public int Step { get; }
    public bool Window { get; }
    public bool Inverse { get; }
    public bool OneSided { get; }

    private SpectralTransform(OperationKind kind, int axis, int? length, int step,
        bool window, bool inverse, bool oneSided) : base(kind)
    {
        if (axis is < 0 or >= 31 || length is <= 0 || kind == OperationKind.STFT && step <= 0)
            throw new InvalidDataException("Invalid spectral dimensions.");
        Axis = axis;
        Length = length;
        Step = step;
        Window = window;
        Inverse = inverse;
        OneSided = oneSided;
    }

    public static SpectralTransform Discrete(int axis, int? length = null, bool inverse = false, bool oneSided = false) =>
        new(OperationKind.DFT, axis, length, 0, false, inverse, oneSided);

    public static SpectralTransform Framed(int step, int? length = null, bool window = false, bool oneSided = true) =>
        new(OperationKind.STFT, 1, length, step, window, false, oneSided);

    public override bool Accepts(int inputs) => inputs == (Window ? 2 : 1);
}
