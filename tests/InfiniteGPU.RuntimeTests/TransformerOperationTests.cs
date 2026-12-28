using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class TransformerOperationTests
{
    private static readonly FxRegionExecutor Executor = new(new RegionRuntime([OrtRegionBackend.Cpu(1)]), default, 1024);
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);
    private static FxTensor Data(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor At(int[] shape, params long[] values) =>
        new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static float[] Read(FxTensor tensor) => MemoryMarshal.Cast<byte, float>(tensor.Data).ToArray();
    private static FxStep Call(string name, int[] slots, params AtenArgument[] args) =>
        new(FxOp.Aten, slots[0], Call: new(name, "", slots, new(args)));

    [Fact]
    public void EmbeddingAndASequenceOfAliasingViewsProduceTheExpectedRows()
    {
        var table = Data([3, 2], 0, 1, 2, 3, 4, 5);
        var region = new FxRegion(0, 2, [
            Call("embedding", [0, 1]),
            Call("reshape", [2], new AtenIntegers("shape", [1, -1])),
            Call("unsqueeze", [3], new AtenInteger("dim", -1)),
            Call("expand", [4], new AtenIntegers("size", [-1, -1, 2])),
            Call("squeeze_copy", [5])
        ], [6]);
        var result = Executor.Execute(region, [table, At([2], 2, 1)], default).Single();
        Assert.Equal(new[] { 4, 2 }, result.Shape);
        Assert.Equal(new float[] { 4, 4, 5, 5, 2, 2, 3, 3 }, Read(result));
        Assert.Throws<InvalidDataException>(() => Executor.Execute(region, [table, At([2], -1, 0)], default));
        Assert.Throws<InvalidDataException>(() => Executor.Execute(region, [table, At([2], 3, 0)], default));
        Assert.Throws<InvalidDataException>(() => Executor.Execute(region, [table, Data([2], 0, 1)], default));
        Assert.Throws<NotSupportedException>(() => Executor.Execute(region with { Outputs = [4] },
            [table, At([2], 0, 1)], default));
    }

    [Fact]
    public void GatherElementsUsesIndicesOnTheSelectedAxisAndRejectsCrossRowShapes()
    {
        var region = new FxRegion(0, 2, [Call("gather", [0, 1], new AtenInteger("dim", -1))], [2]);
        var source = Data([2, 3], 0, 1, 2, 3, 4, 5);
        var output = Executor.Execute(region, [source, At([2, 2], 1, 2, 0, 2)], default);
        Assert.Equal(new float[] { 1, 2, 3, 5 }, Read(output.Single()));
        Assert.Throws<InvalidDataException>(() => Executor.Execute(region, [source, At([3, 1], 0, 1, 2)], default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AttentionHonorsScaleAndCausality(bool causal)
    {
        var query = Data([1, 1, 2, 2], 1, 0, 0, 1);
        var values = Data([1, 1, 2, 2], 6, 0, 0, 6);
        var call = Call("scaled_dot_product_attention", [0, 0, 1], new AtenFlag("is_causal", causal),
            new AtenNumber("scale", Math.Log(2)));
        var output = Executor.Execute(new(0, 2, [call], [2]), [query, values], default).Single();
        var result = Read(output);
        Assert.Equal(causal ? 6f : 4f, result[0], 5);
        Assert.Equal(causal ? 0f : 2f, result[1], 5);
        Assert.Equal(2f, result[2], 5);
        Assert.Equal(4f, result[3], 5);
    }

    [Fact]
    public void AttentionRejectsDropoutInvalidMasksAndOversizedScoresBeforeRunning()
    {
        var schema = AtenOperations.Resolve("scaled_dot_product_attention", "")!;
        var q = F(1, 1, 16, 4);
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [q, q, q], new(new AtenNumber("dropout_p", .5))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [q, q, q, q], new()));
        var mask = new TensorSpec(ScalarType.Bool, [16, 16]);
        var masked = Assert.IsType<Attention>(AtenOperations.Bind(schema, [q, q, q, mask], new()));
        Assert.True(masked.Masked);
        Assert.Throws<InvalidDataException>(() => new Region([q], [new(new Attention(), [0, 0, 0])], [1], 1024));
        var rectangular = RegionShapes.Infer(new Attention(true), [q, F(1, 1, 8, 4), F(1, 1, 8, 4)]);
        Assert.True(rectangular.Matches(q));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new Attention(true), [q, F(1, 1, 8, 4), F(1, 1, 7, 4)]));
    }

    [Fact]
    public void NormalizationUsesTheRequestedEpsilonScaleAndBias()
    {
        var op = Call("layer_norm", [0, 1, 2], new AtenIntegers("normalized_shape", [2]), new AtenNumber("eps", .25));
        var inputs = new[] { Data([1, 2], 1, 3), Data([2], 2, 3), Data([2], -1, 1) };
        var result = Read(Executor.Execute(new(0, 3, [op], [3]), inputs, default).Single());
        Assert.Equal(-1 - 2 / MathF.Sqrt(1.25f), result[0], 5);
        Assert.Equal(1 + 3 / MathF.Sqrt(1.25f), result[1], 5);
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(AtenOperations.Resolve("batch_norm", "")!,
            [F(2, 2), F(2), F(2), F(2), F(2)], new(new AtenFlag("training", true), new AtenNumber("momentum", .1),
                new AtenNumber("eps", 1e-5), new AtenFlag("cudnn_enabled", false))));
    }

    [Fact]
    public void StaticReshapeReadsOnlyItsOwnInitializerAndRetainsElementCount()
    {
        var region = new Region([F(2, 3, 4)], [new(new ShapeTransform(OperationKind.Reshape, [0, -1]), [0])], [1], 256);
        var model = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
        var node = model.Graph.Node.Single();
        Assert.Null(OnnxOperations.Normalize(node, 18, 3));
        var parameter = model.Graph.Initializer.Single();
        var op = OnnxOperations.Normalize(node, 18, 3, parameter)!;
        Assert.Equal(new long[] { 2, 12 }, RegionShapes.Infer(op, [F(2, 3, 4)]).Dimensions.ToArray());
        parameter.Name = "other";
        Assert.Null(OnnxOperations.Normalize(node, 18, 3, parameter));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new ShapeTransform(OperationKind.Reshape, [5, -1]), [F(3, 2)]));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new ShapeTransform(OperationKind.Reshape, [-1, -1]), [F(3, 2)]));
    }
}
