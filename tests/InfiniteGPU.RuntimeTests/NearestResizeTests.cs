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
using AttributeType = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class NearestResizeTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Input = new(ScalarType.Float32, [1, 2, 3, 5]);
    private static readonly float[] Pixels = [.. Enumerable.Range(0, 30).Select(i => (i - 7) * .125f)];

    [Fact]
    public void CompareEveryRevisionToItsSourceGraphAndAReplicatedGrid()
    {
        var expected = new float[240];
        for (int c = 0; c < 2; ++c)
            for (int y = 0; y < 6; ++y)
                for (int x = 0; x < 20; ++x)
                    expected[(c * 6 + y) * 20 + x] = Pixels[(c * 3 + y / 2) * 5 + x / 4];
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        int checks = 0;
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures())
        {
            if (OnnxOperations.Kind(schema) != OperationKind.Resize) continue;
            int opset = schema.Since!.Value;
            foreach (bool bySize in new[] { false, true })
            {
                if (bySize && opset < 13) continue;
                log.WriteLine("{0}@{1} · {2}", schema.Name, opset, bySize ? "sizes" : "scales");
                var (node, parameters) = Source(opset, bySize);
                Assert.Equal(schema.Name, node.OpType);
                schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
                var resize = Assert.IsType<NearestResize>(OnnxOperations.Normalize(node, opset, 4,
                    resizeParameters: parameters.Length == 0 ? null : parameters));
                Assert.Equal(bySize, resize.BySize);
                Region Build(long budget) => new([Input], [new(resize, [0])], [1], budget);
                var program = Build(2048);
                Assert.Equal(new long[] { 1, 2, 6, 20 }, program.Values[^1].Dimensions);
                Assert.Throws<InvalidDataException>(() => Build(program.TensorBytes - 1));
                var model = RegionModel.Compile(program, default);
                PortableRoundTrip.Check(program, model);
                var source = ModelProto.Parser.ParseFrom(model);
                // Upsample-1 uses two named factors. Only its native oracle
                // uses the equivalent full-rank attribute of Upsample-7.
                source.OpsetImport[0].Version = Math.Max(OnnxOperations.MinimumOpset, opset);
                source.Graph.Node[0] = opset == 1 ? Source(7, false).Node : node;
                source.Graph.Initializer.Clear();
                foreach (var entry in parameters)
                    if (entry != null) source.Graph.Initializer.Add(entry);
                using var session = new InferenceSession(source.ToByteArray(), options);
                using var result = session.Run(new[]
                {
                    NamedOnnxValue.CreateFromTensor("t0", new DenseTensor<float>(Pixels, [1, 2, 3, 5]))
                });
                Assert.Equal(expected, result.Single().AsTensor<float>().ToArray());
                byte[] input = MemoryMarshal.AsBytes(Pixels.AsSpan()).ToArray();
                var actual = cpu.Execute(program, [input], default, default);
                var reference = MemoryMarshal.AsBytes(expected.AsSpan()).ToArray();
                Assert.Equal(reference, Assert.Single(actual.Tensors));
                if (opset == 18 && bySize) StrictGpuOracle.VerifyIfRequested(log, program, [input], [reference]);
                checks++;
            }
        }
        Assert.Equal(11, checks);
        log.WriteLine("Verified {0} ONNX Resize and Upsample cases and {1} values over 8 revisions.",
            checks, checks * expected.Length);
    }

    [Fact]
    public void RejectUnsupportedCoordinatesDynamicConflictingAndOversizedInputs()
    {
        var (node, parameters) = Source(18, false);
        PortableOperation? Read() => OnnxOperations.Normalize(node, 18, 4, resizeParameters: parameters);
        Assert.Null(OnnxOperations.Normalize(node, 18, 4));
        var scales = parameters[1]!;
        parameters[1] = null;
        Assert.Null(Read());
        parameters[1] = scales;
        var axes = node.Attribute.Single();
        axes.Ints[1] = -1;
        Assert.Equal(new[] { 2, 3 }, Assert.IsType<NearestResize>(Read()).Axes);
        axes.Ints[1] = -2;
        Assert.Null(Read());
        axes.Ints[1] = 3;
        Assert.NotNull(Read());
        node.Attribute.Add(Text("mode", "cubic"));
        Assert.Null(Read());
        node.Attribute[1] = Text("coordinate_transformation_mode", "align_corners");
        Assert.Null(Read());
        node.Attribute[1] = Text("coordinate_transformation_mode", "asymmetric");
        Assert.Null(Read());
        node.Attribute.Add(Text("nearest_mode", "floor"));
        Assert.NotNull(Read());
        scales.FloatData[0] = 1.5f;
        Assert.Null(Read());
        scales.FloatData[0] = float.PositiveInfinity;
        Assert.Null(Read());
        scales.FloatData[0] = 2;
        scales.RawData = ByteString.CopyFrom(new byte[8]);
        Assert.Null(Read());
        scales.RawData = ByteString.Empty;
        node.Input.Add("sizes");
        Assert.Null(OnnxOperations.Normalize(node, 18, 4, resizeParameters: [.. parameters,
            new TensorProto { Name = "sizes", DataType = 7, Dims = { 2 }, Int64Data = { 6, 20 } }]));
        Assert.Throws<InvalidDataException>(() => new NearestResize(2, [2, int.MaxValue], false));
        Assert.Throws<InvalidDataException>(() => new NearestResize(2, [4, 4], false).OutputShape([1 << 19, 3]));
        Assert.Throws<InvalidDataException>(() => new NearestResize(2, [6, 5], true).OutputShape([4, 5]));
        var aten = AtenOperations.Resolve("upsample_nearest2d", "")!;
        var size = new AtenIntegers("output_size", [6, 20]);
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(aten, [Input],
            new(size, new AtenNumber("scales_h", 1.9))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(aten, [Input],
            new(new AtenIntegers("output_size", [6]))));
        var bound = Assert.IsType<NearestResize>(AtenOperations.Bind(aten, [Input],
            new(size, new AtenNumber("scales_h", 2), new AtenNumber("scales_w", 4))));
        Assert.Equal([1L, 2L, 6L, 20L], bound.OutputShape(Input.Dimensions.AsSpan()));

        static AttributeProto Text(string name, string text) => new()
        {
            Type = AttributeType.String, Name = name, S = ByteString.CopyFromUtf8(text)
        };
    }

    internal static (NodeProto Node, TensorProto?[] Parameters) Source(int opset, bool bySize)
    {
        var node = new NodeProto { OpType = opset < 10 ? "Upsample" : "Resize", Input = { "t0" }, Output = { "t1" } };
        if (opset == 1)
        {
            node.Attribute.Add(new AttributeProto { Name = "height_scale", Type = AttributeType.Float, F = 2 });
            node.Attribute.Add(new AttributeProto { Name = "width_scale", Type = AttributeType.Float, F = 4 });
            return (node, []);
        }
        if (opset == 7)
        {
            node.Attribute.Add(new AttributeProto { Name = "scales", Type = AttributeType.Floats, Floats = { 1, 1, 2, 4 } });
            return (node, []);
        }
        var parameters = new List<TensorProto?>();
        if (opset == 11)
        {
            node.Input.Add("roi");
            parameters.Add(new() { Name = "roi", DataType = 1, Dims = { 8 }, FloatData = { 0, 0, 0, 0, 1, 1, 1, 1 } });
        }
        else if (opset > 11)
        {
            node.Input.Add("");
            parameters.Add(null);
        }
        if (opset >= 18)
            node.Attribute.Add(new AttributeProto { Name = "axes", Type = AttributeType.Ints, Ints = { 2, 3 } });
        if (bySize)
        {
            long[] sizes = opset >= 18 ? [6, 20] : [1, 2, 6, 20];
            node.Input.Add("");
            parameters.Add(null);
            node.Input.Add("sizes");
            parameters.Add(new() { Name = "sizes", DataType = 7, Dims = { sizes.Length }, Int64Data = { sizes } });
        }
        else
        {
            float[] scales = opset >= 18 ? [2, 4] : [1, 1, 2, 4];
            node.Input.Add("scales");
            parameters.Add(new() { Name = "scales", DataType = 1, Dims = { scales.Length }, FloatData = { scales } });
        }
        return (node, [.. parameters]);
    }
}
