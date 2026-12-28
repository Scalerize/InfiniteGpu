using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ImageColumnsTests(ITestOutputHelper log)
{
    private static TensorProto Size(string name, long first, long second) =>
        new() { Name = name, DataType = (int)ScalarType.Int64, Dims = { 2 }, Int64Data = { first, second } };

    [Theory]
    [InlineData(false, false, 432)]
    [InlineData(false, true, 440)]
    [InlineData(true, false, 280)]
    [InlineData(true, true, 132)]
    public void Col2ImAndIm2ColRespectOverlapOrderAndStorage(bool fold, bool batched, long bytes)
    {
        long[] image = batched ? [1, 1, 3, 3] : [1, 3, 3];
        long[] columns = batched ? [1, 4, 4] : [4, 4];
        var source = new TensorSpec(ScalarType.Float32, fold ? columns : image);
        var call = new List<AtenArgument> { new AtenIntegers("kernel_size", [2, 2]), new AtenIntegers("padding", [0, 0]),
            new AtenIntegers("dilation", [1, 1]), new AtenIntegers("stride", [1, 1]) };
        if (fold) call.Add(new AtenIntegers("output_size", [3, 3]));
        var torch = AtenOperations.Resolve(fold ? "col2im" : "im2col", "")!;
        var operation = Assert.IsType<ImageColumns>(AtenOperations.Bind(torch, [source], new([.. call])));
        Region Build(long limit) => new([source], [new(operation, [0])], [1], limit);
        var region = Build(bytes);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        Assert.Equal(fold ? image : columns, region.Values[^1].Dimensions.ToArray());
        var portable = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, portable);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(portable, default));
        if (fold && batched)
        {
            var graph = ModelProto.Parser.ParseFrom(portable).Graph;
            var node = Assert.Single(graph.Node);
            Assert.Equal("Col2Im", node.OpType);
            Assert.Equal(operation, OnnxOperations.Normalize(node, 18, 3, columnParameters: graph.Initializer.ToArray()));
        }
        float[] pixels = [1, 2, 3, 4, 5, 6, 7, 8, 9];
        float[] projected = [1, 2, 4, 5, 2, 3, 5, 6, 4, 5, 7, 8, 5, 6, 8, 9];
        float[] accumulated = [1, 4, 3, 8, 20, 12, 7, 16, 9];
        Verify(region, fold ? projected : pixels, fold ? accumulated : projected);
    }

    [Fact]
    public void OnnxReconstructionAcceptsAsymmetricBordersAndIndependentDilation()
    {
        var image = Size("image", 3, 4);
        var kernel = Size("block", 2, 2);
        var node = new NodeProto
        {
            OpType = "Col2Im", Input = { "t0", "image", "block" }, Output = { "t1" },
            Attribute = { Values("pads", [1, 0, 0, 1]), Values("dilations", [1, 2]), Values("strides", [2, 1]) }
        };
        var op = Assert.IsType<ImageColumns>(OnnxOperations.Normalize(node, 18, 3, columnParameters: [image, kernel]));
        var region = new Region([new(ScalarType.Float32, [1, 4, 6])], [new(op, [0])], [1], 176);
        float[] columns = Enumerable.Range(1, 24).Select(i => (float)i).ToArray();
        float[] expected = [13, 14, 34, 20, 4, 5, 16, 11, 16, 17, 40, 23];
        var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
        original.OpsetImport[0].Version = 18;
        original.Graph.Node[0] = node;
        original.Graph.Initializer.Clear();
        original.Graph.Initializer.Add(image);
        original.Graph.Initializer.Add(kernel);
        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        using var session = new InferenceSession(original.ToByteArray(), options);
        using var native = session.Run([NamedOnnxValue.CreateFromTensor("t0", new DenseTensor<float>(columns, [1, 4, 6]))]);
        Assert.Equal(expected, native.Single().AsTensor<float>().ToArray());
        Verify(region, columns, expected);

        static AttributeProto Values(string name, long[] values) =>
            new() { Name = name, Type = AttributeProto.Types.AttributeType.Ints, Ints = { values } };
    }

    [Fact]
    public void CalibrationSeparatesOverlapBordersAndDilation()
    {
        var steps = new List<RegionStep>();
        foreach (bool overlap in new[] { false, true })
        foreach (bool dilate in new[] { false, true })
        foreach (long[] border in new long[][] { [0, 0], [1, 1], [1, 0, 0, 1] })
        {
            long dx = dilate ? 2 : 1;
            var op = new ImageColumns(OperationKind.Im2Col, [2, 2], [2, overlap ? 1 : dx + 1], [1, dx], border);
            steps.Add(new(op, [0]));
        }
        var region = new Region([new(ScalarType.Float32, [1, 1, 6, 8])], steps.ToArray(),
            Enumerable.Range(1, steps.Count).ToArray(), 1 << 20);
        var cpu = OrtRegionBackend.Cpu(1);
        var checks = RegionCalibration.Measure([new(cpu, 8 << 20)], default, default, region);
        Assert.Equal(24, checks.Measurements.Length);
        Assert.All(checks.Measurements, m => Assert.True(m.Supported, m.ToString()));
    }

    [Fact]
    public void RejectsMismatchedMetadataShapesAndUnsupportedParameters()
    {
        var node = new NodeProto { OpType = "Col2Im", Input = { "data", "image", "block" }, Output = { "out" } };
        var image = Size("image", 3, 3);
        var block = Size("block", 2, 2);
        var operation = Assert.IsType<ImageColumns>(Read(image, block));
        Assert.Null(Read(null, block));
        Assert.Null(Read(image, null));
        Assert.Null(Read(block, image));
        Assert.Null(Read(Size("image", -1, 2), block));
        Assert.Null(Read(image, Size("block", 2, 0)));
        Assert.Null(OnnxOperations.Normalize(node, 17, 3, columnParameters: [image, block]));
        Assert.Null(OnnxOperations.Normalize(node, 18, 2, columnParameters: [image, block]));
        node.Attribute.Add(new AttributeProto { Name = "pads", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 1, 1 } });
        Assert.Null(Read(image, block));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(operation, [new(ScalarType.Float32, [1, 3, 4])]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(operation, [new(ScalarType.Float32, [1, 4, 5])]));
        var extraction = new ImageColumns(OperationKind.Im2Col, [1, 1], [1, 1], [1, 1], [0, 0]);
        Assert.Throws<NotSupportedException>(() => RegionShapes.Infer(extraction, [new(ScalarType.Float32, [1, 1, 512, 512])]));

        PortableOperation? Read(TensorProto? size, TensorProto? kernel) =>
            OnnxOperations.Normalize(node, 18, 3, columnParameters: [size, kernel]);
    }

    private void Verify(Region region, float[] values, float[] expected)
    {
        byte[][] data = [MemoryMarshal.AsBytes(values.AsSpan()).ToArray()];
        byte[] reference = MemoryMarshal.AsBytes(expected.AsSpan()).ToArray();
        using var session = OrtRegionBackend.Cpu(1).Compile(region, default);
        Assert.Equal(reference, Assert.Single(session.Run(data, default)));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [reference]);
    }
}
