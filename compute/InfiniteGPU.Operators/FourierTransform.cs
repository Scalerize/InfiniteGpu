using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

public enum Spectrum { Full, Half, Real, Shift }
public enum FourierScale { None, Orthogonal, ByLength }

/// <summary>Resolved axes and logical signal extents. A half spectrum stores bins 0..floor(n/2).</summary>
public sealed record FourierTransform : PortableOperation
{
    public Spectrum Spectrum { get; }
    public FourierScale Scale { get; }
    public bool Inverse { get; }
    public ImmutableArray<int> Axes { get; }
    public ImmutableArray<int> Lengths { get; }

    public FourierTransform(Spectrum spectrum, FourierScale scale, bool inverse, ReadOnlySpan<int> axes,
        ReadOnlySpan<int> lengths) : base(OperationKind.Fourier)
    {
        if (!Enum.IsDefined(spectrum) || !Enum.IsDefined(scale) || axes.Length is < 1 or > 32 ||
            lengths.Length != axes.Length || spectrum == Spectrum.Shift && scale != FourierScale.None) throw Invalid();
        for (int i = 0; i < axes.Length; ++i)
            if (axes[i] is < 0 or >= 32 || lengths[i] < 1 || axes[..i].Contains(axes[i])) throw Invalid();
        Spectrum = spectrum;
        Scale = scale;
        Inverse = inverse;
        Axes = [.. axes];
        Lengths = [.. lengths];
    }

    public override bool Accepts(int inputs) => inputs == 1;
    private static InvalidDataException Invalid() => new("Invalid Fourier dimensions or normalization mode.");
}
