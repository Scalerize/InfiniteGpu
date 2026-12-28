using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed partial class TensorMetadata
{
    public SparseStorage? CompressedLayout { get; private init; }
    public long ReservedSparseBytes { get; private init; }

    /// <summary>Compute the actual reservation of an uninitialized ATen compressed
    /// matrix. Elide it only when the graph observes exclusively its descriptor.</summary>
    public static TensorMetadata PrivateCompressed(SparseStorage storage, ReadOnlySpan<long> size, long entries,
        long denseDimensions, ReadOnlySpan<long> blockSize, ScalarType indexType, long memoryLimit)
    {
        if (size is not [> 0, > 0] || denseDimensions != 0 || entries < 0 ||
            indexType is not (ScalarType.Int32 or ScalarType.Int64) ||
            storage is not (SparseStorage.Csr or SparseStorage.Csc or SparseStorage.Bsr or SparseStorage.Bsc))
            throw new InvalidDataException("Expected a rank-two compressed allocation.");
        var specification = new TensorSpec(ScalarType.Float32, size);
        bool blocked = storage is SparseStorage.Bsr or SparseStorage.Bsc;
        if (blocked ? blockSize is not [> 0, > 0] || size[0] % blockSize[0] != 0 || size[1] % blockSize[1] != 0
            : !blockSize.IsEmpty)
            throw new InvalidDataException("Invalid sparse allocation block size.");
        long rows = blocked ? size[0] / blockSize[0] : size[0];
        long columns = blocked ? size[1] / blockSize[1] : size[1];
        if (entries > rows * columns) throw new InvalidDataException("More entries than sparse matrix positions.");
        long compressed = storage is SparseStorage.Csr or SparseStorage.Bsr ? rows : columns;
        int indexWidth = indexType == ScalarType.Int32 ? 4 : 8;
        long blockElements = blocked ? blockSize[0] * blockSize[1] : 1;
        long reservation = checked(indexWidth * (compressed + 1 + entries) + entries * blockElements * sizeof(float));
        if (reservation > memoryLimit) throw new InvalidDataException("Sparse allocation exceeds the byte limit.");
        return new(specification, 2, entries) { CompressedLayout = storage, ReservedSparseBytes = reservation };
    }

    public static bool ReadsAllocationMetadata(TensorProperty property) =>
        property is TensorProperty.SparseAxes or TensorProperty.DenseAxes or TensorProperty.StoredEntries or
            TensorProperty.Dimension or TensorProperty.Dimensions or TensorProperty.Rank or
            TensorProperty.ElementCount or TensorProperty.ElementSize;
}

