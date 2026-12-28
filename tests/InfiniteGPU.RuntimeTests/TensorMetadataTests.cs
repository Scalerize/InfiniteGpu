using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorMetadataTests
{
    [Fact]
    public void LogicalAxesAreIndependentOfPhysicalStorage()
    {
        var descriptor = new TensorMetadata(new(ScalarType.Float32, [2, 1, 7]), [7, 50, 1], 9);
        Assert.True(descriptor.Read(TensorProperty.IsContiguous).Scalar.Boolean);
        Assert.Equal(50L, descriptor.Read(TensorProperty.Stride, -2).Scalar.Integer);
        Assert.Equal(1L, descriptor.Read(TensorProperty.Dimension, -2).Scalar.Integer);
        Assert.Equal(14L, descriptor.Read(TensorProperty.ElementCount).Scalar.Integer);
        Assert.Equal(9L, descriptor.Read(TensorProperty.StorageOffset).Scalar.Integer);
        var other = new TensorMetadata(new(ScalarType.Int32, [2, 1, 7]), [1, 2, 2], 0);
        Assert.True(descriptor.Read(TensorProperty.SameShape, other: other).Scalar.Boolean);
        Assert.False(other.Read(TensorProperty.IsContiguous).Scalar.Boolean);
        Assert.Throws<InvalidDataException>(() => other.Read(TensorProperty.Dimension, -4));
        Assert.Throws<InvalidDataException>(() => other.Read(TensorProperty.Stride, 3));
        Assert.Throws<InvalidDataException>(() => other.Read(TensorProperty.SameShape));
        Assert.Throws<InvalidDataException>(() => other.Read(TensorProperty.Strides, 0));
    }

    [Fact]
    public void ChannelsLastIsRankSensitiveAndScalarsHaveNoLeadingAxis()
    {
        var image = new TensorMetadata(new(ScalarType.Float32, [2, 3, 5, 7]), [105, 1, 21, 3], 0);
        Assert.True(image.Read(TensorProperty.IsContiguous, order: TensorOrder.ChannelsLast2D).Scalar.Boolean);
        Assert.False(image.Read(TensorProperty.IsContiguous, order: TensorOrder.ChannelsLast3D).Scalar.Boolean);
        Assert.False(image.Read(TensorProperty.IsContiguous).Scalar.Boolean);
        var volume = new TensorMetadata(new(ScalarType.Float32, [2, 3, 5, 7, 2]), [210, 1, 42, 6, 3], 0);
        Assert.True(volume.Read(TensorProperty.IsContiguous, order: TensorOrder.ChannelsLast3D).Scalar.Boolean);
        var scalar = new TensorMetadata(new(ScalarType.Bool, []), [], 0);
        Assert.True(scalar.Read(TensorProperty.Dimensions).IsVector);
        Assert.Empty(scalar.Read(TensorProperty.Dimensions).Vector);
        Assert.False(scalar.Read(TensorProperty.IsSigned).Scalar.Boolean);
        Assert.Equal(1L, scalar.Read(TensorProperty.ElementCount).Scalar.Integer);
        Assert.Throws<NotSupportedException>(() => scalar.Read(TensorProperty.FirstDimension));
        Assert.Throws<InvalidDataException>(() => new TensorMetadata(image.Specification, [1, 2, 3, -1], 0));
        Assert.Throws<OverflowException>(() => new TensorMetadata(image.Specification, [long.MaxValue, 1, 1, 1], 1));
    }
}
