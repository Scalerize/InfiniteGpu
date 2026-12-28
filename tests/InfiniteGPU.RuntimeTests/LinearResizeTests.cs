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

public sealed class LinearResizeTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BilinearMatchesTheOriginalModelAndAnAffinePlane(bool aligned)
    {
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var image = new TensorSpec(ScalarType.Float32, [1, 2, 3, 5]);
        float[] pixels = [.. Enumerable.Range(0, 30).Select(i => (i - 7) * .125f)];
        byte[] input = MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
        int checks = 0;
        foreach (var signature in LibrarySchemas.Standard.EnumerateSignatures())
        {
            if (OnnxOperations.Kind(signature) != OperationKind.Resize || signature.Since is not int opset || opset < 11)
                continue;
            foreach (bool bySize in new[] { false, true })
            {
                if (bySize && opset < 13) continue;
                var (node, parameters) = NearestResizeTests.Source(opset, bySize);
                node.Attribute.Add(Text("mode", "linear"));
                if (aligned) node.Attribute.Add(Text("coordinate_transformation_mode", "align_corners"));
                var resize = Assert.IsType<LinearResize>(OnnxOperations.Normalize(node, opset, 4,
                    resizeParameters: parameters));
                var schema = AtenOperations.Resolve("upsample_bilinear2d", "")!;
                var aten = Assert.IsType<LinearResize>(AtenOperations.Bind(schema, [image],
                    new(new AtenIntegers("output_size", [6, 20]), new AtenFlag("align_corners", aligned))));
                Assert.Equal(aten.Sampling, resize.Sampling);
                Region Build(ResizeOperation op, long budget) => new([image], [new(op, [0])], [1], budget);
                const long bytes = (30 + 240) * sizeof(float) + 4 * sizeof(long);
                var region = Build(resize, bytes);
                Assert.Equal(bytes, region.TensorBytes);
                Assert.Equal(7 * 240L, RegionWork.Estimate(region));
                Assert.Throws<InvalidDataException>(() => Build(resize, bytes - 1));
                var canonical = RegionModel.Compile(region, default);
                Assert.Equal(canonical, RegionModel.Compile(Build(aten, bytes), default));
                PortableRoundTrip.Check(region, canonical);
                Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(canonical, default));
                var source = ModelProto.Parser.ParseFrom(canonical);
                source.OpsetImport[0].Version = opset;
                source.Graph.Node[0] = node;
                source.Graph.Initializer.Clear();
                foreach (var entry in parameters)
                    if (entry != null) source.Graph.Initializer.Add(entry);
                using var session = new InferenceSession(source.ToByteArray(), options);
                using var result = session.Run(new[]
                {
                    NamedOnnxValue.CreateFromTensor("t0", new DenseTensor<float>(pixels, [1, 2, 3, 5]))
                });
                var actual = Assert.Single(cpu.Execute(region, [input], default, default).Tensors);
                Check(result.Single().AsTensor<float>().ToArray());
                Check(MemoryMarshal.Cast<byte, float>(actual));
                checks++;
            }
        }
        Assert.Equal(7, checks);
        log.WriteLine("Bilinear · {0} ONNX source graphs and {1} values, aligned={2}.", checks, checks * 240, aligned);

        void Check(ReadOnlySpan<float> values)
        {
            Assert.Equal(240, values.Length);
            for (int i = 0; i < values.Length; ++i)
            {
                double y = aligned ? i / 20 % 6 * 2d / 5 : Math.Clamp((i / 20 % 6 + .5) / 2 - .5, 0, 2);
                double x = aligned ? i % 20 * 4d / 19 : Math.Clamp((i % 20 + .5) / 4 - .5, 0, 4);
                double expected = (i / 120 * 15 + y * 5 + x - 7) / 8;
                Assert.InRange(Math.Abs(values[i] - expected), 0, 2e-6);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void EverySpatialRankHasSeparateLinearProbes(int spatial)
    {
        long[] shape = [1, 1, .. Enumerable.Repeat(2L, spatial)];
        var input = new TensorSpec(ScalarType.Float32, shape);
        var data = Enumerable.Range(1, 1 << spatial).Select(i => (float)i).ToArray();
        byte[][] values = [MemoryMarshal.AsBytes(data.AsSpan()).ToArray()];
        foreach (bool aligned in new[] { false, true })
        {
            int width = aligned ? 3 : 4;
            long[] sizes = [1, 1, .. Enumerable.Repeat((long)width, spatial)];
            var resize = new LinearResize(shape.Length, sizes, true, aligned);
            var program = new Region([input], [new(resize, [0])], [1], 4096);
            var result = new float[program.Values[^1].Bytes / sizeof(float)];
            for (int i = 0; i < result.Length; ++i)
            {
                result[i] = 1;
                for (int k = 0, p = i; k < spatial; ++k, p /= width)
                {
                    float coordinate = aligned ? (p % width) / 2f : Math.Clamp((p % width) * .5f - .25f, 0f, 1f);
                    result[i] += (1 << k) * coordinate;
                }
            }
            byte[] expected = MemoryMarshal.AsBytes(result.AsSpan()).ToArray();
            using var cpu = OrtRegionBackend.Cpu(1).Compile(program, default);
            Assert.Equal(expected, Assert.Single(cpu.Run(values, default)));
            log.WriteLine("Linear rank {0} · aligned={1}.", spatial, aligned);
            StrictGpuOracle.VerifyIfRequested(log, program, values, [expected]);
        }
    }

    [Fact]
    public void RejectsUnsupportedAxesAndTransforms()
    {
        var (node, parameters) = NearestResizeTests.Source(18, false);
        node.Attribute.Add(Text("mode", "linear"));
        PortableOperation? Read() => OnnxOperations.Normalize(node, 18, 4, resizeParameters: parameters);
        Assert.IsType<LinearResize>(Read());
        node.Attribute.Add(Text("coordinate_transformation_mode", "asymmetric"));
        Assert.Null(Read());
        node.Attribute[2] = Text("nearest_mode", "ceil");
        Assert.Null(Read());
        node.Attribute[2] = new AttributeProto { Name = "antialias", Type = AttributeProto.Types.AttributeType.Int, I = 1 };
        Assert.Null(Read());
        Assert.Throws<InvalidDataException>(() => new LinearResize(2, [4, 4], true, true));
        Assert.Throws<InvalidDataException>(() => new LinearResize(3, [1, 2, 4], true, false).OutputShape([1, 1, 2]));
        Assert.Throws<InvalidDataException>(() => new LinearResize(3, [1, 1, 3], true, false).OutputShape([1, 1, 2]));
        var op = AtenOperations.Resolve("upsample_bilinear2d", "")!;
        var size = new AtenIntegers("output_size", [6, 10]);
        TensorSpec[] inputs = [new(ScalarType.Float32, [1, 2, 3, 5])];
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(op, inputs, new(size)));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(op, inputs,
            new(size, new AtenFlag("align_corners", false), new AtenNumber("scales_h", 1.5))));
    }

    private static AttributeProto Text(string name, string value) => new()
    {
        Name = name, S = ByteString.CopyFromUtf8(value), Type = AttributeProto.Types.AttributeType.String
    };
}
