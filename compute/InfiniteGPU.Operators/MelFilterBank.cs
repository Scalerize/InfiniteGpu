namespace InfiniteGPU.Compute.Operators;

/// <summary>Triangular filters for the nonnegative frequencies of a real spectrum.</summary>
public sealed record MelFilterBank : PortableOperation
{
    public int Bands { get; }
    public int Length { get; }
    public int Rate { get; }
    public float Lower { get; }
    public float Upper { get; }
    public int Bins => Length / 2 + 1;

    public MelFilterBank(int bands, int length, int rate, float lower, float upper) : base(OperationKind.MelWeightMatrix)
    {
        if (bands is < 1 or > TensorLiteral.MaximumElements) throw new ArgumentOutOfRangeException(nameof(bands));
        // Range generates the bin indices in FP32, which must distinguish each successive integer.
        if (length < 1 || length / 2 >= 1 << 24) throw new ArgumentOutOfRangeException(nameof(length));
        if (rate < 1) throw new ArgumentOutOfRangeException(nameof(rate));
        if (!float.IsFinite(lower) || lower < 0) throw new ArgumentOutOfRangeException(nameof(lower));
        if (!float.IsFinite(upper) || upper <= lower || 2d * upper > rate ||
            (length + 1d) * upper / rate >= length / 2 + 1) throw new ArgumentOutOfRangeException(nameof(upper));
        Bands = bands;
        Length = length;
        Rate = rate;
        Lower = lower;
        Upper = upper;
    }

    // ONNX-17 divides by the number of breakpoints, including the two end points.
    public int[] Breakpoints()
    {
        var result = new int[Bands + 2];
        double start = 2595 * Math.Log10(1 + Lower / 700d);
        double step = (2595 * Math.Log10(1 + Upper / 700d) - start) / result.Length;
        for (int i = 0; i < result.Length; ++i)
        {
            double hz = 700 * (Math.Pow(10, (start + i * step) / 2595) - 1);
            result[i] = (int)Math.Floor((Length + 1) * hz / Rate);
            if ((uint)result[i] >= (uint)Bins) throw new InvalidDataException("A Mel breakpoint exceeds the spectrum.");
        }
        return result;
    }

    // As with other immutable sources, the sole input anchors the operation in the graph.
    public override bool Accepts(int inputs) => inputs == 1;
}
