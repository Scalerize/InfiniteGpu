using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Place pooled samples at distinct source coordinates and leave other cells zero.</summary>
public sealed record MaxUnpooling : PortableOperation
{
    public Pooling? Windows { get; }
    public ImmutableArray<long> OutputSize { get; }
    public bool GlobalIndices => Windows != null;
    public int SpatialRank => Windows?.Axes.Length ?? OutputSize.Length;

    // ONNX numbers cells across the entire batched tensor. The pooling attributes
    // recover the output extent when no explicit third input has been supplied.
    public MaxUnpooling(Pooling windows) : base(OperationKind.MaxUnpool)
    {
        if (windows is not { Kind: OperationKind.MaxPool } || windows.Axes.Length is not (2 or 3) ||
            windows.Axes.Any(axis => axis.Dilation != 1))
            throw new InvalidDataException("Expected two or three non-dilated unpooling axes.");
        Windows = windows;
        OutputSize = [];
    }

    // ATen returns a separate zero-based coordinate space for every channel.
    public MaxUnpooling(ReadOnlySpan<long> outputSize) : base(OperationKind.MaxUnpool)
    {
        if (outputSize.Length is not (2 or 3) || outputSize.ContainsAnyExceptInRange(1L, (long)int.MaxValue))
            throw new InvalidDataException("Invalid unpooling size.");
        OutputSize = [.. outputSize];
    }

    public override bool Accepts(int inputs) => inputs == 2;
}
