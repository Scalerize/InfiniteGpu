using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Formats.HuggingFace;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class NeuralOperationTests
{
    private static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);

    [Fact]
    public void GemmPreservesOrientationAndUnidirectionalBiasAcrossAllSources()
    {
        TensorSpec[] inputs = [F(2, 3), F(2, 3), F(2)];
        var image = new ImageLayer(ImageOperation.Linear, "projection", new(2, 0, 0));
        var torch = AtenOperations.Bind(AtenOperations.Resolve("linear", "")!, inputs, new());
        var hf = ImageOperations.Normalize(image, hasBias: true);
        Assert.Equal(hf, torch);
        var (result, op) = Execute(torch, inputs, [[1, 2, 3, 0, -1, 2], [1, 0, -1, 3, 1, 0], [4, -2]]);
        Assert.Equal(torch, op);
        Assert.Equal(new float[] { 2, 3, 2, -3 }, result);
        var scaled = new Gemm(true, false, true, .5f, -2f);
        (result, op) = Execute(scaled, [F(2, 1), F(2, 2), F()], [[2, 4], [1, -3, 0, 2], [1]]);
        Assert.Equal(scaled, op);
        Assert.Equal(new float[] { -1, -1 }, result);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(scaled, [F(2, 1), F(2, 2), F(2, 1)]));
        Assert.Throws<InvalidDataException>(() => new Gemm(true, false, false, float.NaN));
    }

    [Theory]
    [InlineData("gelu", -.158655254f)]
    [InlineData("gelu_pytorch_tanh", -.15880801f)]
    [InlineData("swish", -.26894142f)]
    [InlineData("quick_gelu", -.15420423f)]
    [InlineData("mish", -.30340146f)]
    public void NegativeActivationPreservesItsExactVariant(string name, float expected)
    {
        var native = ImageOperations.Activation(name)!;
        var (result, op) = Execute(native, [F(1)], [[-1]]);
        Assert.Equal(native, op);
        Assert.Equal(expected, result.Single(), 5);
    }

    [Fact]
    public void ClipRetainsTheOptionalPortPositionAndRejectsVectors()
    {
        var clip = new Clip(false, true);
        var (result, op) = Execute(clip, [F(3), F()], [[-5, 0, 12], [4]]);
        Assert.Equal(clip, op);
        Assert.Equal(new float[] { -5, 0, 4 }, result);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(clip, [F(3), F(1)]));
    }

    [Theory]
    [InlineData(false, 1f)]
    [InlineData(true, .25f)]
    public void AveragePoolPreservesExplicitPaddingAndItsDivisor(bool include, float first)
    {
        var image = new ImageLayer(ImageOperation.AveragePool, "pool", new(1, 3, 3),
            Size: new(2, 2), Stride: new(1, 1), Padding: new(1, 1), Dilation: new(1, 1), IncludePad: include);
        var pool = Assert.IsType<Pooling>(ImageOperations.Normalize(image));
        var (result, op) = Execute(pool, [F(1, 1, 2, 2)], [[1, 2, 3, 4]]);
        var normalized = Assert.IsType<Pooling>(op);
        Assert.Equal(include, normalized.IncludePad);
        Assert.True(normalized.Axes.AsSpan().SequenceEqual(pool.Axes.AsSpan()));
        Assert.Equal(9, result.Length);
        Assert.Equal(first, result[0]);
        Assert.Equal(2.5f, result[4]);
    }

    [Fact]
    public void PoolingRejectsUnsupportedRoundingAndInvalidLayout()
    {
        var node = new NodeProto { OpType = "MaxPool", Input = { "input" }, Output = { "output" },
            Attribute = { new AttributeProto { Name = "kernel_shape", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 2, 2 } } } };
        Assert.NotNull(OnnxOperations.Normalize(node, 18, 4));
        Assert.Null(OnnxOperations.Normalize(node, 18, 3));
        node.Attribute.Add(new AttributeProto { Name = "ceil_mode", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
        Assert.Null(OnnxOperations.Normalize(node, 18, 4));
        Assert.Throws<InvalidDataException>(() => new Pooling(OperationKind.MaxPool, [2], [], [2], []));
        Assert.Throws<InvalidDataException>(() => new Pooling(OperationKind.MaxPool, [4], [], [], []).OutputShape([1, 1, 2]));
    }

    private static (float[] Values, PortableOperation? Operation) Execute(PortableOperation operation,
        TensorSpec[] inputs, float[][] values)
    {
        var program = new Region(inputs, [new(operation, [.. Enumerable.Range(0, inputs.Length)])],
            [inputs.Length], 4096);
        var model = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
        var read = OnnxOperations.Normalize(model.Graph.Node.Single(), model.OpsetImport.Single().Version,
            inputs[0].Dimensions.Length);
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        byte[][] data = values.Select(x => MemoryMarshal.AsBytes(x.AsSpan()).ToArray()).ToArray();
        var result = runtime.Execute(program, data, default, default).Tensors.Single();
        return (MemoryMarshal.Cast<byte, float>(result).ToArray(), read);
    }
}
