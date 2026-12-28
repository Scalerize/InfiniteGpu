using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>One ordered projection of a maximum and its index within the source channel.</summary>
public sealed record IndexedPooling : PortableOperation
{
    public Pooling? Windows { get; }
    public ImmutableArray<long> OutputSize { get; }
    public bool Indices { get; }
    public int SpatialRank => Windows?.Axes.Length ?? OutputSize.Length;

    public IndexedPooling(Pooling windows, bool indices) : base(OperationKind.IndexedMaxPool)
    {
        if (windows is not { Kind: OperationKind.MaxPool })
            throw new InvalidDataException("Indexed pooling needs maximum windows.");
        Windows = windows;
        OutputSize = [];
        Indices = indices;
    }

    public IndexedPooling(ReadOnlySpan<long> outputSize, bool indices) : base(OperationKind.IndexedMaxPool)
    {
        if (outputSize.Length is < 1 or > 3 || outputSize.ContainsAnyExceptInRange(1L, (long)int.MaxValue))
            throw new InvalidDataException("Invalid adaptive output size.");
        OutputSize = [.. outputSize];
        Indices = indices;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public bool Follows(IndexedPooling first) => Indices && !first.Indices &&
        (Windows != null && first.Windows != null && Windows.Axes.AsSpan().SequenceEqual(first.Windows.Axes.AsSpan()) ||
         Windows == null && first.Windows == null && OutputSize.AsSpan().SequenceEqual(first.OutputSize.AsSpan()));
}
