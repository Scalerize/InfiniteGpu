using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class TransformerEncoderTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void EncoderSharesTheAttentionKernelAndAccountsForBothResiduals(bool pre, bool gelu)
    {
        var binding = AtenOperations.BindCall(Schema, Inputs, Args(pre, gelu));
        var op = Assert.IsType<TransformerEncoder>(binding.Operation);
        Assert.Equal(pre, op.NormFirst);
        Assert.Equal(gelu, op.UseGelu);
        Region Build(long budget) => new(Inputs, [new(op, [.. binding.Operands])], [13], budget);
        const int limit = 1048;
        var program = Build(limit);
        Assert.Equal(limit, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(limit - 1));
        var work = RegionWork.Estimate(program, out var arithmetic);
        Assert.Equal(112, arithmetic.MatMul);
        Assert.Equal(72, arithmetic.Attention);
        Assert.True(arithmetic.Fits(work));
        var graph = RegionModel.Compile(program, default);
        var nodes = ModelProto.Parser.ParseFrom(graph).Graph.Node;
        Assert.Single(nodes, n => n.OpType == "Attention");
        Assert.Equal(4, nodes.Count(n => n.OpType == "MatMul"));
        Assert.Equal(2, nodes.Count(n => n.OpType == "LayerNormalization"));
        Assert.Single(nodes, n => n.OpType == (gelu ? "Gelu" : "Relu"));
        Assert.Equal(pre, nodes[0].OpType == "LayerNormalization");
        PortableRoundTrip.Check(program, graph);
        byte[][] data = [Bytes(-.5f, .5f, .5f, -.5f), new byte[48], new byte[24], Bytes(1, 0, 0, 1),
            Bytes(.5f, .5f), Bytes(1, 1), Bytes(0, 0), Bytes(1, 1), Bytes(0, 0), Bytes(1, 1, -1, -1, 2, 2),
            Bytes(0, 0, 0), Bytes(1, 2, 3, 3, 2, 1), Bytes(.25f, .25f)];
        byte[] expected = pre ? Bytes(.25f, 1.25f, 1.25f, .25f) : data[0];
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default).Tensors;
        Assert.Equal(expected, Assert.Single(result));
        StrictGpuOracle.VerifyIfRequested(log, program, data, [expected]);
    }

    [Fact]
    public void EncoderOutputMustBeAnUnobservedPrivateClone()
    {
        var inputs = Inputs.Select(s => new FxTensor(FxElementType.Float32,
            [.. s.Dimensions.Select(d => checked((int)d))], new byte[s.Bytes])).ToArray();
        FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
        FxStep Write(int source, int destination) => new(FxOp.Aten, source,
            Call: new(Schema.Name, "out", [source, .. Enumerable.Range(1, 12), destination], Args()));
        var valid = new FxRegion(0, 13, [Clone(0), Write(0, 13), Clone(14)], [15]);
        var bound = new FxBinding(valid, inputs, 4096, default);
        Assert.Equal("out", bound.Program.Steps[1].Contract?.Schema?.Overload);
        Reject(valid with { Outputs = [13, 15] });
        Reject(valid with { Outputs = [14, 15] });
        Reject(valid with { Steps = [Clone(0), Write(13, 13), Clone(14)] });
        Reject(new(0, 13, [Write(0, 0), Clone(13)], [14]));
        Assert.Throws<NotSupportedException>(() => new FxBinding(valid, inputs, 4096, default, RegionPhase.Forward));

        void Reject(FxRegion region) =>
            Assert.Throws<NotSupportedException>(() => new FxBinding(region, inputs, 4096, default));
    }

    [Fact]
    public void EncoderRejectsMasksAndInvalidLayersBeforeExecution()
    {
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(Schema, Inputs, Args(false, true, new AtenInteger("mask_type", 0))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(Schema, [.. Inputs, Fp(2, 2)], Args()));
        Assert.Throws<InvalidDataException>(() => new TransformerEncoder(4, 3, false, false, 1e-5f));
        Assert.Throws<InvalidDataException>(() => new TransformerEncoder(4, 1, false, false, 0));
        Assert.Throws<InvalidDataException>(() => new TransformerEncoder(4, 1, false, false, float.PositiveInfinity));
        for (int i = 0; i < Inputs.Length; ++i)
        {
            var damaged = Inputs;
            damaged[i] = Fp(7);
            Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(Schema, damaged, Args()));
        }
    }

    private static LibrarySchema Schema => AtenOperations.Resolve("_transformer_encoder_layer_fwd", "")!;
    private static AtenArguments Args(bool pre = false, bool gelu = false, params AtenArgument[] extra) =>
        new([new AtenInteger("embed_dim", 2), new AtenInteger("num_heads", 2), new AtenFlag("use_gelu", gelu),
            new AtenFlag("norm_first", pre), new AtenNumber("eps", .75), .. extra]);
    private static TensorSpec[] Inputs => [Fp(1, 2, 2), Fp(6, 2), Fp(6), Fp(2, 2), Fp(2),
        Fp(2), Fp(2), Fp(2), Fp(2), Fp(3, 2), Fp(3), Fp(2, 3), Fp(2)];
    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
