using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class SparseMetadataTests
{
    [Fact]
    public void StoredEntriesIncludeDuplicatesAndExplicitZeroesWithoutReadingPayloads()
    {
        var spec = new TensorSpec(ScalarType.Float32, [2, 2, 4]);
        var descriptor = TensorMetadata.Coordinate(spec, [2, 5], [5, 4]);
        Assert.True(descriptor.IsCoo);
        Assert.Equal(5L, descriptor.Read(TensorProperty.StoredEntries).Scalar.Integer);
        Assert.Equal(2L, descriptor.Read(TensorProperty.SparseAxes).Scalar.Integer);
        Assert.Equal(1L, descriptor.Read(TensorProperty.DenseAxes).Scalar.Integer);
        Assert.Equal(16L, descriptor.Read(TensorProperty.ElementCount).Scalar.Integer);
        Assert.Throws<NotSupportedException>(() => descriptor.Read(TensorProperty.Strides));
        Assert.Throws<NotSupportedException>(() => descriptor.Read(TensorProperty.IsContiguous));
        var empty = TensorMetadata.Coordinate(spec, [3, 0], [0]);
        Assert.Equal(0L, empty.Read(TensorProperty.StoredEntries).Scalar.Integer);
        Assert.Throws<InvalidDataException>(() => TensorMetadata.Coordinate(spec, [2, 1], [1, 5]));
        Assert.Throws<InvalidDataException>(() => TensorMetadata.Coordinate(spec, [2, 1], [2, 4]));
        Assert.Throws<InvalidDataException>(() => TensorMetadata.Coordinate(spec, [0, 1], [1, 2, 2, 4]));
        Assert.Throws<InvalidDataException>(() => TensorMetadata.Coordinate(spec, [4, 1], [1]));
        Assert.Throws<InvalidDataException>(() => TensorMetadata.Coordinate(spec, [3, -1], [-1]));
        Assert.Throws<InvalidDataException>(() => TensorMetadata.Coordinate(spec, [3, long.MaxValue], [long.MaxValue]));
    }

    [Fact]
    public void DenseTransposesAreDistinctFromHolesAndOverlappingViews()
    {
        var spec = new TensorSpec(ScalarType.Float32, [2, 1, 3]);
        var transposed = new TensorMetadata(spec, [1, long.MaxValue, 2], 0);
        Assert.True(transposed.Read(TensorProperty.NonOverlappingAndDense).Scalar.Boolean);
        Assert.False(transposed.Read(TensorProperty.IsContiguous).Scalar.Boolean);
        Assert.Equal(0L, transposed.Read(TensorProperty.SparseAxes).Scalar.Integer);
        Assert.Equal(3L, transposed.Read(TensorProperty.DenseAxes).Scalar.Integer);
        Assert.Throws<NotSupportedException>(() => transposed.Read(TensorProperty.CooSparseAxes));
        Assert.Throws<NotSupportedException>(() => transposed.Read(TensorProperty.StoredEntries));
        foreach (long stride in new long[] { 0, 1, 3 })
        {
            var broken = new TensorMetadata(spec, [1, 1, stride], 0);
            Assert.False(broken.Read(TensorProperty.NonOverlappingAndDense).Scalar.Boolean);
        }
        var channel = new TensorMetadata(new(ScalarType.UInt8, [2, 3], true, 1), [3, 1], 0);
        Assert.Equal(1L, channel.Read(TensorProperty.ElementSize).Scalar.Integer);
    }

    [Fact]
    public void StrideOrderAcceptsPaddedImagesButRejectsAmbiguousChannels()
    {
        const TensorProperty like = TensorProperty.MatchesStrides;
        const TensorOrder order = TensorOrder.ChannelsLast2D;
        var image = new TensorMetadata(new(ScalarType.Float32, [2, 3, 5, 7]), [120, 1, 24, 3], 0);
        Assert.True(image.Read(like, order: order).Scalar.Boolean);
        Assert.False(image.Read(TensorProperty.IsContiguous, order: order).Scalar.Boolean);
        Assert.False(image.Read(like, order: TensorOrder.ChannelsLast3D).Scalar.Boolean);
        var ambiguous = new TensorMetadata(new(ScalarType.Float32, [2, 1, 1, 1]), [1, 1, 1, 1], 0);
        Assert.False(ambiguous.Read(like, order: order).Scalar.Boolean);
        var volume = new TensorMetadata(new(ScalarType.Float32, [2, 3, 5, 7, 2]), [210, 1, 42, 6, 3], 0);
        Assert.True(volume.Read(like, order: TensorOrder.ChannelsLast3D).Scalar.Boolean);
    }
}
