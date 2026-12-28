using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class CompressedAllocationTests
{
    [Theory]
    [InlineData(SparseStorage.Csr, 4, 76)]
    [InlineData(SparseStorage.Csc, 8, 164)]
    [InlineData(SparseStorage.Bsr, 4, 160)]
    [InlineData(SparseStorage.Bsc, 8, 200)]
    public void TheDescriptorReservesBothIndexArraysWithoutReadingThem(SparseStorage layout, int width, long bytes)
    {
        long[] block = layout is SparseStorage.Bsc or SparseStorage.Bsr ? [2,3] : [];
        TensorMetadata Allocate(long limit) => TensorMetadata.PrivateCompressed(layout, [8,12], 5, 0,
            block, width == 4 ? ScalarType.Int32 : ScalarType.Int64, limit);
        var descriptor = Allocate(bytes);
        Assert.Equal(bytes, descriptor.ReservedSparseBytes);
        Assert.Equal(new ScalarValue(5L), descriptor.Read(TensorProperty.StoredEntries).Scalar);
        Assert.Equal(new ScalarValue(12L), descriptor.Read(TensorProperty.Dimension, 1).Scalar);
        Assert.False(descriptor.IsCoo);
        Assert.Throws<InvalidDataException>(() => Allocate(bytes - 1));
        Assert.Throws<NotSupportedException>(() => descriptor.Read(TensorProperty.Strides));
        Assert.Throws<NotSupportedException>(() => descriptor.Read(TensorProperty.Coalesced));
    }

    [Fact]
    public void UnalignedBlocksOvercommittedCountsAndInvalidIndicesAreRejected()
    {
        static TensorMetadata Allocate(int count, long[] block, ScalarType type) =>
            TensorMetadata.PrivateCompressed(SparseStorage.Bsr, [8,12], count, 0, block, type, 4096);
        Assert.Throws<InvalidDataException>(() => Allocate(1, [2,5], ScalarType.Int32));
        Assert.Throws<InvalidDataException>(() => Allocate(1, [0,3], ScalarType.Int64));
        Assert.Throws<InvalidDataException>(() => Allocate(17, [2,3], ScalarType.Int64));
        Assert.Throws<InvalidDataException>(() => Allocate(1, [2,3], ScalarType.Float32));
    }
}

