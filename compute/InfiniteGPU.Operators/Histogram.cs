using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Row-major histograms. Legacy uses the direct bin formula of histc.
/// Uniform and Explicit retain ATen's last-interval inclusion and normalized density.
/// Counts has fixed capacity and rejects input indices that would extend the output.</summary>
public enum HistogramMethod { Legacy, Uniform, Explicit, Counts }

public sealed record Histogram : PortableOperation
{
    public const int Limit = 65536;
    public ImmutableArray<long> Bins { get; }
    public HistogramMethod Method { get; }
    public bool CoordinateRows { get; }
    public bool Weighted { get; }
    public bool Density { get; }
    public int EdgeAxis { get; }
    public float Minimum { get; }
    public float Maximum { get; }
    public int Dimensions => Bins.Length;

    public Histogram(HistogramMethod method, ReadOnlySpan<long> bins, bool coordinateRows = false,
        bool weighted = false, bool density = false, int edgeAxis = -1, float minimum = 0, float maximum = 0)
        : base(method == HistogramMethod.Counts ? OperationKind.BinCount : OperationKind.Histogram)
    {
        if (!Enum.IsDefined(method) || bins.Length is < 1 or > 8 || bins.ContainsAnyExceptInRange(1L, (long)Limit) ||
            bins.Length != 1 && !coordinateRows || edgeAxis < -1 || edgeAxis >= bins.Length ||
            !float.IsFinite(minimum) || !float.IsFinite(maximum) || maximum < minimum ||
            method != HistogramMethod.Legacy && (minimum != 0 || maximum != 0) ||
            method == HistogramMethod.Legacy && weighted ||
            method is HistogramMethod.Legacy or HistogramMethod.Counts && (coordinateRows || density || edgeAxis >= 0))
            throw new InvalidDataException("Invalid histogram shape or options.");
        int cells = 1;
        foreach (long axis in bins)
        {
            if (cells > (1 << 22) / axis) throw new InvalidDataException("Histogram exceeds its cell budget.");
            cells *= (int)axis;
        }
        Method = method;
        Bins = [.. bins];
        CoordinateRows = coordinateRows;
        Weighted = weighted;
        Density = density;
        EdgeAxis = edgeAxis;
        Minimum = minimum;
        Maximum = maximum;
    }

    public override bool Accepts(int inputs) =>
        inputs == 1 + (Weighted ? 1 : 0) + (Method == HistogramMethod.Explicit ? Bins.Length : 0);
}
