namespace InfiniteGPU.Compute.Operators;

/// <summary>Real signal analysis or synthesis with a real, optionally supplied window.
/// The spectrum has Complex64 bins in frequency-major, frame-minor order.</summary>
public sealed record WindowedFourier : PortableOperation
{
    public int Length { get; }
    public int Hop { get; }
    public int Width { get; }
    public bool Window { get; }
    public bool Inverse { get; }
    public bool Center { get; }
    public bool Normalized { get; }
    public bool OneSided { get; }
    public int? OutputLength { get; }

    public WindowedFourier(int length, int hop, int width, bool window, bool inverse,
        bool center, bool normalized, bool oneSided, int? outputLength = null) : base(OperationKind.Fourier)
    {
        if (length <= 0 || hop <= 0 || width <= 0 || width > length ||
            inverse && hop > width || outputLength is <= 0 || !inverse && outputLength.HasValue)
            throw new InvalidDataException("Invalid windowed Fourier parameters.");
        Length = length;
        Hop = hop;
        Width = width;
        Window = window;
        Inverse = inverse;
        Center = center;
        Normalized = normalized;
        OneSided = oneSided;
        OutputLength = outputLength;
    }

    public override bool Accepts(int inputs) => inputs == (Window ? 2 : 1);
}
