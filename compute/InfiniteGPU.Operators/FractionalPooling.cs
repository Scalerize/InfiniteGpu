using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Sliding maxima with explicitly supplied per-channel offsets.
/// No random generator or model state travels with the operation.</summary>
public sealed record FractionalPooling : PortableOperation
{
    public ImmutableArray<long> Kernel { get; }
    public ImmutableArray<long> OutputSize { get; }
    public bool Indices { get; }
    public int SpatialRank => Kernel.Length;

    public FractionalPooling(ReadOnlySpan<long> kernel, ReadOnlySpan<long> outputSize, bool indices)
        : base(OperationKind.FractionalPool)
    {
        if (kernel.Length is not (2 or 3) || outputSize.Length != kernel.Length ||
            kernel.ContainsAnyExceptInRange(1L, 65536L) || outputSize.ContainsAnyExceptInRange(1L, 65536L))
            throw new InvalidDataException("A fractional pool requires 2D or 3D windows.");
        Kernel = [.. kernel];
        OutputSize = [.. outputSize];
        Indices = indices;
    }

    public override bool Accepts(int inputs) => inputs == 2;

    public bool Follows(FractionalPooling first) => Indices && !first.Indices &&
        Kernel.AsSpan().SequenceEqual(first.Kernel.AsSpan()) &&
        OutputSize.AsSpan().SequenceEqual(first.OutputSize.AsSpan());
}
