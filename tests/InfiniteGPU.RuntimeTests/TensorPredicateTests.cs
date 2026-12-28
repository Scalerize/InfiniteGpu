using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorPredicateTests
{
    [Fact]
    public void MaskReadsNoDataBytesAndRequiresContiguousPrefixes()
    {
        var input = new TensorMetadata(new(ScalarType.Float32, [2, 3, 5]), [15, 5, 1], 0);
        var mask = new TensorMetadata(new(ScalarType.Bool, [2, 3]), [3, 1], 0);
        bool Aligned(byte[] x, byte[] m) =>
            TensorPredicates.Evaluate(TensorProperty.LeftAligned, input, x, mask, m, default).Scalar.Boolean;
        Assert.True(Aligned([], [1, 1, 1, 0, 0, 0]));
        Assert.True(Aligned([], [1, 1, 0, 1, 0, 0]));
        Assert.False(Aligned([], [1, 1, 0, 1, 0, 1]));
        Assert.Throws<NotSupportedException>(() => Aligned([0], [1, 1, 0, 1, 0, 0]));
        Assert.Throws<NotSupportedException>(() => Aligned([], [1, 0]));
    }

    [Fact]
    public void CloseAndEqualRespectSignedZeroNonFiniteValuesAndRelativeTolerance()
    {
        var spec = new TensorMetadata(new(ScalarType.Float32, [3]), [1], 0);
        bool Test(TensorProperty property, float[] a, float[] b, bool nan = false) =>
            TensorPredicates.Evaluate(property, spec, MemoryMarshal.AsBytes(a.AsSpan()), spec,
                MemoryMarshal.AsBytes(b.AsSpan()), default,
                nan ? new(OperationKind.IsClose, equalNaN: true) : null).Scalar.Boolean;
        Assert.True(Test(TensorProperty.AllEqual, [-0f, 1, 2], [0, 1, 2]));
        Assert.False(Test(TensorProperty.AllEqual, [0, float.NaN, 2], [0, float.NaN, 2]));
        Assert.False(Test(TensorProperty.AllClose, [0, float.NaN, 2], [0, float.NaN, 2]));
        Assert.True(Test(TensorProperty.AllClose, [0, float.NaN, 2], [0, float.NaN, 2], true));
        Assert.False(Test(TensorProperty.AllClose, [0, 1, 2], [0, float.PositiveInfinity, 2]));
        Assert.True(Test(TensorProperty.AllClose, [0, 1, 2], [0, 1.000001f, 2]));
    }

    [Fact]
    public void RefuseOversizedOrCancelledPredicates()
    {
        var spec = new TensorMetadata(new(ScalarType.UInt8, [TensorPredicates.MaximumInputBytes]), [1], 0);
        var bytes = new byte[TensorPredicates.MaximumInputBytes];
        Assert.Throws<NotSupportedException>(() => TensorPredicates.Evaluate(TensorProperty.AllEqual,
            spec, bytes, spec, bytes, default));
        Assert.Throws<OperationCanceledException>(() => TensorPredicates.Evaluate(TensorProperty.AllEqual,
            spec, bytes, spec, bytes, new CancellationToken(true)));
    }
}
