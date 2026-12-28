namespace InfiniteGPU.Compute.Operators;

/// <summary>A projected bound of the histogram-free, greedy affine clipping search.</summary>
public sealed record QuantizationSearch : PortableOperation
{
    public int Elements { get; }
    public int Bins { get; }
    public double Ratio { get; }
    public int Bits { get; }
    public bool Minimum { get; }
    public int IterationLimit => checked(Bins * 2 + 1);
    public long Work => checked((long)Elements * (3 + 12 * (1 + 2 * IterationLimit)));

    public QuantizationSearch(int elements, int bins, double ratio, int bits, bool minimum)
        : base(OperationKind.LinearAlgebra)
    {
        if (elements is < 1 or > int.MaxValue / sizeof(float) || bins is < 1 or > 8192 ||
            (long)elements * (2 * bins + 1) > 128_000_000 ||
            !double.IsFinite(ratio) || ratio is < 0 or > 1 || bits is not (2 or 4 or 8))
            throw new InvalidDataException("Invalid quantization range search.");
        (Elements, Bins, Ratio, Bits, Minimum) = (elements, bins, ratio, bits, minimum);
    }

    public override bool Accepts(int inputs) => inputs == 1;
    public bool PairsWith(QuantizationSearch next) => !Minimum && next.Minimum && Elements == next.Elements &&
        Bins == next.Bins && Ratio == next.Ratio && Bits == next.Bits;
}
