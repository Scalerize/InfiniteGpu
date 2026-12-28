using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SharedAttentionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AdditiveAndBooleanMasksHonorTheSourceRevision(bool boolean)
    {
        TensorSpec[] inputs = [Fp(1, 1, 2, 1), Fp(1, 1, 3, 1), Fp(1, 1, 3, 1),
            new(boolean ? ScalarType.Bool : ScalarType.Float32, [2, 1])];
        byte[][] data = [Bytes(0, 0), Bytes(0, 0, 0), Bytes(2, 10, 12),
            boolean ? [1, 0] : Bytes(0, float.NegativeInfinity)];
        var sdpa = Bind(inputs);
        var v23 = Normalize(23, 4, Source("mask"));
        var v24 = Normalize(24, 4, Source("mask"));
        Assert.Equal(v23, sdpa);
        Assert.True(v24.PadShortMask);
        Close([8, 0], Execute(Plan(inputs, v23), data));
        Close([2, 0], Execute(Plan(inputs, v24), data));
    }

    [Fact]
    public void EachQueryHeadHasItsOwnMaskWhenKeysAreShared()
    {
        TensorSpec[] inputs = [Fp(1, 4, 2, 2), Fp(1, 2, 3, 2), Fp(1, 2, 3, 1), new(ScalarType.Bool, [4, 2, 3])];
        var gqa = Bind(inputs, new AtenFlag("enable_gqa", true));
        Assert.Equal(Normalize(23, 4, Source("mask")), gqa);
        Assert.Throws<NotSupportedException>(() => Bind(inputs));
        var plan = Plan(inputs, gqa);
        Assert.True(AttentionLayout.Resolve(gqa, inputs).RepeatHeads);
        byte[][] data = [new byte[inputs[0].Bytes], new byte[inputs[1].Bytes], Bytes(2, 10, 12, 4, 6, 8),
            [1, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 1, 1, 1, 1, 0, 0, 1, 1, 1, 0, 1, 0, 0]];
        Close([2, 0, 10, 7, 6, 8, 5, 4], Execute(plan, data));
        Assert.Throws<InvalidDataException>(() => Plan(inputs, gqa, plan.TensorBytes - 1));
        Assert.Equal(plan.TensorBytes, Plan(inputs, gqa, plan.TensorBytes).TensorBytes);
    }

    [Fact]
    public void CausalRectanglesKeepTheUpperLeftFrontierWithoutHistory()
    {
        TensorSpec[] inputs = [Fp(1, 2, 2, 1), Fp(1, 1, 3, 1), Fp(1, 1, 3, 1)];
        var node = Source();
        node.Attribute.Add(Integer("is_causal", 1));
        var attention = Normalize(24, 4, node);
        Assert.Equal(attention, Bind(inputs, new AtenFlag("is_causal", true), new AtenFlag("enable_gqa", true)));
        Close([2, 6, 2, 6], Execute(Plan(inputs, attention), [Bytes(0, 0, 0, 0), Bytes(0, 0, 0), Bytes(2, 10, 12)]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PriorKeyAndValueTokensMoveTheCausalFrontier(bool masked)
    {
        TensorSpec q = Fp(1, 1, 2, 1), past = Fp(1, 1, 1, 1);
        var node = Source(masked ? "mask" : "", "key_cache", "value_cache");
        node.Attribute.Add(Integer("is_causal", 1));
        var attention = Normalize(24, 4, node);
        TensorSpec[] inputs = masked ? [q, q, q, new(ScalarType.Bool, [1, 3]), past, past] : [q, q, q, past, past];
        var data = new List<byte[]> { Bytes(0, 0), Bytes(0, 0), Bytes(10, 12) };
        if (masked) data.Add([1, 0, 1]);
        data.Add(Bytes(0));
        data.Add(Bytes(2));
        var result = Execute(Plan(inputs, attention), data.ToArray());
        Close(masked ? [2, 7] : [6, 8], result);
        Assert.True(attention.HasPast);
        Assert.Throws<InvalidDataException>(() => Plan(inputs[..^1], attention));
        inputs[^1] = Fp(1, 1, 2, 1);
        Assert.Throws<InvalidDataException>(() => Plan(inputs, attention));
    }

    [Fact]
    public void PackedQueryChannelsUseDistinctKeyAndValueWidths()
    {
        TensorSpec[] inputs = [Fp(1, 2, 8), Fp(1, 3, 4), Fp(1, 3, 2), Fp(2, 3)];
        var node = Source("bias");
        node.Attribute.Add(Integer("q_num_heads", 4));
        node.Attribute.Add(Integer("kv_num_heads", 2));
        var op = Normalize(23, 3, node);
        var plan = Plan(inputs, op);
        Assert.Equal(new long[] { 1, 2, 4 }, plan.Values[^1].Dimensions.ToArray());
        var result = Execute(plan, [new byte[inputs[0].Bytes], new byte[inputs[1].Bytes], Bytes(2, 4, 10, 6, 12, 8),
            Bytes(0, 0, 0, float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity)]);
        Close([8, 8, 6, 6, 0, 0, 0, 0], result);
    }

    [Fact]
    public void InvalidShapesAndUncontrolledRandomnessStopBeforeDispatch()
    {
        var q = Fp(1, 4, 2, 3);
        Assert.Throws<InvalidDataException>(() => Plan([q, Fp(1, 3, 2, 3), Fp(1, 3, 2, 3)], new()));
        Assert.Throws<InvalidDataException>(() => Plan([q, q, q, Fp(2, 2, 2)], new(masked: true)));
        Assert.Throws<InvalidDataException>(() => Plan([q, q, q, new(ScalarType.Int64, [2, 2])], new(masked: true)));
        Assert.Throws<NotSupportedException>(() => Bind([q, q, q], new AtenNumber("dropout_p", 0.1)));
        Assert.Throws<NotSupportedException>(() => Bind([q, q, q, q], new AtenFlag("is_causal", true)));
        Assert.Null(OnnxOperations.Normalize(Source("", "past"), 24, 4));
        var malformed = Source();
        malformed.Attribute.Add(Integer("q_num_heads", 3));
        malformed.Attribute.Add(Integer("kv_num_heads", 2));
        Assert.Null(OnnxOperations.Normalize(malformed, 24, 3));
        Assert.Null(OnnxOperations.Normalize(malformed, 24, 4));
    }

    private static Attention Bind(TensorSpec[] inputs, params AtenArgument[] arguments) =>
        Assert.IsType<Attention>(AtenOperations.Bind(AtenOperations.Resolve("scaled_dot_product_attention", "")!,
            inputs, new(arguments)));
    private static Attention Normalize(int opset, int rank, NodeProto node) =>
        Assert.IsType<Attention>(OnnxOperations.Normalize(node, opset, rank));
    private static Region Plan(TensorSpec[] inputs, Attention operation, long maximum = 1 << 20) =>
        new(inputs, [new(operation, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], maximum);
    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static NodeProto Source(params string[] rest) => new()
    {
        OpType = "Attention", Input = { "q", "k", "v", rest }, Output = { "y" }
    };
    private static AttributeProto Integer(string key, int value) => new() { Name = key, Type = AttributeKind.Int, I = value };

    private static float[] Execute(Region plan, byte[][] data)
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        return MemoryMarshal.Cast<byte, float>(Assert.Single(runtime.Execute(plan, data, default, default).Tensors)).ToArray();
    }

    private static void Close(float[] expected, float[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < actual.Length; i++) Assert.InRange(Math.Abs(actual[i] - expected[i]), 0, 1e-5f);
    }
}
