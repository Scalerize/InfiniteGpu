using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using Xunit;
using Q = InfiniteGPU.Runtime.ModelQuery;
using T = InfiniteGPU.Compute.Operators.ScalarType;
using V = InfiniteGPU.Runtime.QueryValue;

namespace InfiniteGPU.RuntimeTests;

public sealed class ModelQueryTests
{
    [Fact]
    public void EveryTypePairIsSymmetricButScalarPriorityFollowsRank()
    {
        T[] native = [T.Bool, T.UInt8, T.Int8, T.Int16, T.Int32, T.Int64, T.Float16, T.BFloat16,
            T.Float32, T.Float64, T.Complex64, T.Complex128];
        foreach (var a in native)
        foreach (var b in native)
        {
            var common = NumericPromotion.Promote(a, b);
            Assert.Equal(NumericPromotion.Promote(b, a), common);
            Assert.True(NumericPromotion.CanCast(a, common));
            Assert.True(NumericPromotion.CanCast(b, common));
            Assert.Equal(new V(common), ModelQueries.Evaluate(Q.TensorPair, [new(a, false), new(b, false)]));
            Assert.Equal(new V(common), ModelQueries.Evaluate(Q.TensorPair, [new(a, true), new(b, true)]));
        }

        Assert.Equal(T.Float32, NumericPromotion.Promote(T.Float16, T.BFloat16));
        Assert.Equal(T.Float16, NumericPromotion.Promote(T.Float16, T.Int64));
        Assert.Equal(T.Int16, NumericPromotion.Promote(T.UInt8, T.Int8));
        Assert.Equal(new V(T.Float32), ModelQueries.Evaluate(Q.TensorPair, [new(T.Float32, false), new(T.Float64, true)]));
        Assert.Equal(new V(T.Complex64), ModelQueries.Evaluate(Q.TensorPair, [new(T.Complex128, true), new(T.Float32, false)]));
        Assert.Equal(new V(T.Float64), ModelQueries.Evaluate(Q.ScalarPair, [V.Integer(1), new(new ScalarValue(.2))], T.Float64));
        Assert.False(NumericPromotion.CanCast(T.Float32, T.Int64));
        Assert.True(NumericPromotion.CanCast(T.Float64, T.Float16));
        Assert.False(NumericPromotion.CanCast(T.Complex64, T.Float64));
        Assert.Throws<NotSupportedException>(() => NumericPromotion.Promote(T.Float8E5M2, T.Float16));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.TensorScalar, [new(T.Float16, true), new(T.Int64)]));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.TensorScalar,
            [new(T.Float16, true), new(new ScalarValue(System.Numerics.Complex.One))]));
    }

    [Theory]
    [InlineData("cpu")]
    [InlineData("cuda:0")]
    [InlineData("mps:1")]
    [InlineData("xpu:127")]
    [InlineData("meta")]
    public void DevicesAreLogicalValues(string text)
    {
        var device = ModelDevice.Parse(text);
        Assert.Equal(text, device.ToString());
        var other = ModelDevice.Indexed(device.Type, device.Index ?? 0);
        Assert.Equal(V.Boolean(device.Index != null), ModelQueries.Evaluate(Q.DeviceEqual, [new(device), new(other)]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("cpu:00")]
    [InlineData("Cuda")]
    [InlineData("xx")]
    [InlineData("cuda:-2")]
    [InlineData("cuda:128")]
    [InlineData("cpu:")]
    [InlineData("cpu:1:0")]
    [InlineData("cpu:1\0")]
    public void RejectsInvalidDeviceIndicesAndUnknownDevices(string invalid) =>
        Assert.Throws<NotSupportedException>(() => ModelDevice.Parse(invalid));

    [Fact]
    public void GuardsRejectUnboundOrInconsistentValues()
    {
        Assert.Equal(default(QueryValue), ModelQueries.Evaluate(Q.SizeRange, [V.Integer(0), default, V.Integer(3)]));
        Assert.Equal(default(QueryValue), ModelQueries.Evaluate(Q.SizeRange, [V.Integer(3), default, V.Integer(3)]));
        Assert.Equal(default(QueryValue), ModelQueries.Evaluate(Q.Range, [V.Integer(-1), default, V.Integer(1)]));
        Assert.Throws<InvalidDataException>(() => ModelQueries.Evaluate(Q.SizeRange, [V.Integer(-1), default, default]));
        Assert.Throws<InvalidDataException>(() => ModelQueries.Evaluate(Q.SizeRange, [V.Integer(1), default, V.Integer(2)]));
        Assert.Throws<InvalidDataException>(() => ModelQueries.Evaluate(Q.Range, [V.Integer(1), V.Integer(4), V.Integer(3)]));
        Assert.Throws<InvalidDataException>(() => ModelQueries.Evaluate(Q.Assert, [V.Integer(0), new("sensitive")]));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.Unwrap, [default]));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.Hash, [new(T.Int32, true)]));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.Is, [new("same"), new("same")]));
        Assert.Equal(V.Boolean(true), ModelQueries.Evaluate(Q.Is, [default, default]));
        Assert.Equal(V.Boolean(true), ModelQueries.Evaluate(Q.IsNot, [V.Integer(0), default]));
        Assert.Equal(V.Boolean(false), ModelQueries.Evaluate(Q.Is, [V.Integer(1L << 60), V.Integer((1L << 60) + 1)]));
        Assert.Equal(Enum.GetValues<ModelQuery>().Length, AtenOperations.QuerySignatures.Count());
    }

    [Fact]
    public void PendingFuturesAndUnverifiedEnumMembersAreNotConstants()
    {
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.CompletedFuture, [V.Boolean(false), V.Integer(2)]));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.CompletedFuture, [V.Boolean(true), new(T.Float32, true)]));
        Assert.Equal(V.Integer(long.MinValue), ModelQueries.Evaluate(Q.CompletedFuture, [V.Boolean(true), V.Integer(long.MinValue)]));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.EnumEqual, [V.Integer(4), V.Integer(4)]));
        Assert.Equal(V.Boolean(false), ModelQueries.Evaluate(Q.EnumEqual, [new([0L,0L]), new([1L,0L])]));
        Assert.Equal(V.Boolean(true), ModelQueries.Evaluate(Q.EnumNotEqual, [new([0L,0L]), new([0L,1L])]));
    }

    [Fact]
    public void AttentionChoiceUsesSourceLayoutAndCurrentBackendFlags()
    {
        const EnvironmentRead flags = EnvironmentRead.FlashAttention | EnvironmentRead.MathAttention;
        var available = new ModelEnvironment(flags, flags);
        var operand = new V(new TensorMetadata(new(T.Float32, [1, 2, 3, 4]), [24, 12, 4, 1], 0));
        V[] args = [operand, operand, operand, default, V.Integer(0), V.Boolean(false), default, V.Boolean(false)];
        V Choose() => ModelQueries.Evaluate(Q.AttentionBackend, args, environment: available);
        Assert.Equal(V.Integer(1), Choose());
        args[1] = new(new TensorMetadata(new(T.Float32, [1, 2, 3, 4]), [48, 24, 8, 2], 0));
        Assert.Equal(V.Integer(0), Choose());
        args[1] = operand;
        args[3] = new(new TensorMetadata(new(T.Float32, [3, 3]), [3, 1], 0)
            { Status = new(RequiresGradient: true) });
        Assert.Equal(V.Integer(0), Choose());
        args[3] = default;
        Assert.Equal(V.Integer(0), ModelQueries.Evaluate(Q.AttentionBackend, args,
            environment: new(flags, EnvironmentRead.MathAttention)));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.AttentionBackend, args));
        args[4] = new(new ScalarValue(.1));
        Assert.Equal(V.Integer(0), Choose());
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.AttentionBackend, args,
            environment: new(flags, EnvironmentRead.FlashAttention)));
    }

    [Fact]
    public void ContextReadsAreExplicitAndKeepModelFlagsSeparateFromPlacement()
    {
        const EnvironmentRead flags = EnvironmentRead.AutocastType | EnvironmentRead.GradEnabled |
                                      EnvironmentRead.VulkanAvailable | EnvironmentRead.CpuCapability;
        var active = new ModelEnvironment(flags, EnvironmentRead.GradEnabled, "AVX512", T.BFloat16, T.Float16);
        Assert.Equal(V.Boolean(true), ModelQueries.Evaluate(Q.GradEnabled, [], environment: active));
        Assert.Equal(V.Boolean(false), ModelQueries.Evaluate(Q.VulkanAvailable, [], environment: active));
        Assert.Equal(new V(T.BFloat16), ModelQueries.Evaluate(Q.AutocastType, [new("cpu")], environment: active));
        Assert.Equal(new V(T.Float16), ModelQueries.Evaluate(Q.AutocastType, [new("cuda")], environment: active));
        Assert.Equal(new V("AVX512"), ModelQueries.Evaluate(Q.CpuCapability, [], environment: active));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.GradEnabled, []));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.CpuAutocast, [], environment: active));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.GradEnabled, [default], environment: active));
        Assert.Throws<NotSupportedException>(() => ModelQueries.Evaluate(Q.AutocastType, [new("xpu")], environment: active));
    }
}
