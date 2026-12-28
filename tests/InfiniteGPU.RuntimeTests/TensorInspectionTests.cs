using System.Numerics;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorInspectionTests
{
    [Fact]
    public void ConversionHonorsRankTypeAndFullIntegerPrecision()
    {
        const long exact = 9_007_199_254_740_993;
        var integer = new TensorMetadata(new(ScalarType.Int64, []), [], 0, false, null, element: BitConverter.GetBytes(exact));
        Assert.Equal(exact, integer.Read(TensorProperty.ImplicitInteger).Scalar.Integer);
        Assert.Equal(exact, integer.Read(TensorProperty.Item).Scalar.Integer);
        var real = new TensorMetadata(new(ScalarType.Float32, []), [], 0, false, null, element: BitConverter.GetBytes(-8.75f));
        Assert.Equal(-8L, real.Read(TensorProperty.AsInteger).Scalar.Integer);
        Assert.Equal(-8.75d, real.Read(TensorProperty.ImplicitFloat).Scalar.Real);
        Assert.Throws<NotSupportedException>(() => real.Read(TensorProperty.ImplicitInteger));
        var vector = new TensorMetadata(new(ScalarType.Int32, [1]), [1], 0, false, null, element: BitConverter.GetBytes(0));
        Assert.False(vector.Read(TensorProperty.AsBoolean).Scalar.Boolean);
        Assert.Throws<NotSupportedException>(() => vector.Read(TensorProperty.ImplicitScalar));
        var missing = new TensorMetadata(new(ScalarType.Int32, []), [], 0);
        Assert.Throws<NotSupportedException>(() => missing.Read(TensorProperty.Item));
        Assert.Throws<NotSupportedException>(() => new TensorMetadata(new(ScalarType.Int32, [2]), [1], 0, false, null, element: new byte[8]));
        Assert.Throws<NotSupportedException>(() => new TensorMetadata(new(ScalarType.Int32, []), [], 0, false, null, element: new byte[3]));
        var nan = new TensorMetadata(new(ScalarType.Float32, []), [], 0, false, null, element: BitConverter.GetBytes(float.NaN));
        Assert.Throws<NotSupportedException>(() => nan.Read(TensorProperty.AsInteger));
    }

    [Fact]
    public void ComplexConversionKeepsBothPartsAndRefusesLossyRealCasts()
    {
        var c = new TensorMetadata(new(ScalarType.Complex64, []), [], 0, false, null,
            element: [.. BitConverter.GetBytes(2.5f), .. BitConverter.GetBytes(-7f)]);
        Assert.Equal(new Complex(2.5, -7), c.Read(TensorProperty.ImplicitComplex).Scalar.Number);
        Assert.Throws<NotSupportedException>(() => c.Read(TensorProperty.AsFloat));
        var a = new TensorMetadata(new(ScalarType.Int8, []), [], 0, false, null, element: [255]);
        var b = new TensorMetadata(new(ScalarType.Float32, []), [], 0, false, null, element: BitConverter.GetBytes(2.5f));
        Assert.Equal(new Complex(-1, 2.5), a.Read(TensorProperty.ComplexParts, other: b).Scalar.Number);
        Assert.Equal(new Complex(-1, 1), a.Read(TensorProperty.ComplexReal, part: new ScalarValue(true)).Scalar.Number);
        Assert.Equal(new Complex(2.5, -1), a.Read(TensorProperty.ComplexImaginary, part: new ScalarValue(2.5d)).Scalar.Number);
    }

    [Fact]
    public void StorageCapacityCannotStandInForAliasing()
    {
        var spec = new TensorSpec(ScalarType.Float32, [2, 3]);
        TensorMetadata Layout(int group = 0, long bytes = 48, int offset = 0) =>
            new(spec, [3, 1], offset, false, null, storageGroup: group, storageBytes: bytes);
        var first = Layout();
        Assert.True(first.Read(TensorProperty.SameStorageView, other: Layout()).Scalar.Boolean);
        Assert.False(first.Read(TensorProperty.SameStorageView, other: Layout(group: 1)).Scalar.Boolean);
        Assert.False(first.Read(TensorProperty.SameStorageView, other: Layout(offset: 1)).Scalar.Boolean);
        Assert.True(first.Read(TensorProperty.SameStorageElements, other: Layout(group: 1)).Scalar.Boolean);
        Assert.Throws<InvalidDataException>(() => Layout(bytes: 24, offset: 1));
        Assert.Throws<InvalidDataException>(() => Layout(bytes: 25));
        Assert.Throws<InvalidDataException>(() => Layout(group: -1));
        Assert.Equal(0L, first.Read(TensorProperty.InternalOverlap).Scalar.Integer);
        Assert.Equal(1L, new TensorMetadata(spec, [0, 1], 0).Read(TensorProperty.InternalOverlap).Scalar.Integer);
        Assert.Equal(2L, new TensorMetadata(spec, [4, 1], 0).Read(TensorProperty.InternalOverlap).Scalar.Integer);
    }
}
