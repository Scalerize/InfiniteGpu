using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class GridSamplingTests
{
    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(22)]
    public void NormalizedSamplingAgreesWithSourceAndSeparableReference(int revision)
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        int count = 0;
        foreach (var grid in GridProbe.Cases(OperationKind.GridSample))
        {
            if (grid.ReflectFirst || revision < 20 && grid.Rank == 5) continue;
            var key = new ProbeKind(OperationKind.GridSample, ScalarType.Float32) { Grid = grid };
            var probe = new CalibrationProbe(key, 13);
            var program = probe.Program;
            var (data, expected) = probe.Data(3);
            var source = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
            var node = source.Graph.Node[^1];
            source.Graph.Node.Clear();
            source.Graph.Node.Add(node);
            node.Input[1] = source.Graph.Input[1].Name;
            source.OpsetImport[0].Version = revision;
            if (revision < 20 && grid.Method != GridInterpolation.Nearest)
            {
                var mode = node.Attribute.Single(a => a.Name == "mode");
                mode.S = ByteString.CopyFromUtf8(grid.Method == GridInterpolation.Cubic ? "bicubic" : "bilinear");
            }

            var operation = Assert.IsType<GridSampling>(OnnxOperations.Normalize(node, revision, grid.Rank));
            Assert.Equal(program.Steps[0].Operation, operation);
            Assert.Equal(key, ProbeKind.Of(program, program.Steps[0]));
            Assert.True(RegionWork.Estimate(program) >= operation.Taps * (expected.Length / 4));
            Compare(expected, OnnxRevisionTests.RunOriginal(source, program, data, options), grid, "source");
            Compare(expected, Assert.Single(runtime.Execute(program, data, default, default).Tensors), grid, "region");
            ++count;
        }
        Assert.Equal(revision == 16 ? 18 : 30, count);
    }

    [Fact]
    public void BothTransformRanksUseTheSameShapeAndSizeContract()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        foreach (var grid in GridProbe.Cases(OperationKind.AffineGrid))
        {
            var key = new ProbeKind(OperationKind.AffineGrid, ScalarType.Float32) { Grid = grid };
            var probe = new CalibrationProbe(key, 9);
            var program = probe.Program;
            var (data, expected) = probe.Data(7);
            var model = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
            var node = model.Graph.Node.Single();
            var size = model.Graph.Initializer.Single();
            var parsed = Assert.IsType<AffineGrid>(OnnxOperations.Normalize(node, 20, 3, size));
            Assert.Equal(grid.Align, parsed.AlignCorners);
            Assert.Equal(key, ProbeKind.Of(program, program.Steps[0]));
            var source = new Region([program.Values[0]], [new(parsed, [0])], [1], 8192);
            Assert.True(source.Values[^1].Matches(program.Values[^1]));
            Compare(expected, OnnxRevisionTests.RunOriginal(model, program, data, options), grid, "source");
            Compare(expected, Assert.Single(runtime.Execute(source, data, default, default).Tensors), grid, "region");
            size.Name = "unrelated";
            Assert.Null(OnnxOperations.Normalize(node, 20, 3, size));
            Assert.Null(OnnxOperations.Normalize(node, 20, 3));
        }
    }

    [Fact]
    public void AffineAndSamplingComposeOverBatchesChannelsAndSingletons()
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var program = new Region([new(ScalarType.Float32, [2, 2, 1, 3]), new(ScalarType.Float32, [2, 2, 3])],
            [new(new AffineGrid([2, 2, 1, 3], true), [1]),
             new(new GridSampling(4, GridInterpolation.Linear, GridPadding.Border, true), [0, 2])], [2, 3], 2048);
        // The large coefficient on y cannot shift x on a unit-height grid.
        var result = runtime.Execute(program,
            [Floats(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12), Floats(1, 10, 0, 0, 1, 0, -1, 10, 0, 0, 1, 0)], default, default);
        Compare(Floats(-1, 0, 0, 0, 1, 0, 1, 0, 0, 0, -1, 0), result.Tensors[0], default, "affine");
        Compare(Floats(1, 2, 3, 4, 5, 6, 9, 8, 7, 12, 11, 10), result.Tensors[1], default, "composition");
    }

    [Fact]
    public void ReflectionIsAppliedBeforeRoundingForTorchHalfPixelTies()
    {
        foreach (var grid in GridProbe.Cases(OperationKind.GridSample).Where(p => p.ReflectFirst))
        {
            var key = new ProbeKind(OperationKind.GridSample, ScalarType.Float32) { Grid = grid };
            var probe = new CalibrationProbe(key, 13);
            var (data, expected) = probe.Data(2);
            var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
            Compare(expected, Assert.Single(runtime.Execute(probe.Program, data, default, default).Tensors), grid, "nearest");
        }
    }

    [Fact]
    public void RejectsUnknownModesUntrustedSizesUnsupportedLayoutsAndExcessiveMemory()
    {
        var mode = new AttributeProto { Name = "mode", Type = AttributeKind.String, S = ByteString.CopyFromUtf8("cubic") };
        var node = new NodeProto { OpType = "GridSample", Input = { "data", "grid" }, Output = { "out" }, Attribute = { mode } };
        Assert.Null(OnnxOperations.Normalize(node, 16, 4));
        Assert.Null(OnnxOperations.Normalize(node, 20, 5));
        mode.S = ByteString.CopyFromUtf8("bilinear");
        Assert.Null(OnnxOperations.Normalize(node, 22, 4));
        node.Attribute.Clear();
        node.Attribute.Add(new AttributeProto { Name = "align_corners", Type = AttributeKind.Int, I = 2 });
        Assert.Null(OnnxOperations.Normalize(node, 20, 4));
        Assert.Throws<InvalidDataException>(() => new AffineGrid([1, 2, -1, 3], false));
        Assert.Throws<InvalidDataException>(() => AffineGrid.Dimensions([2, 2, 3], [1, 2, 2, 2]));
        Assert.Throws<NotSupportedException>(() => new GridSampling(5, GridInterpolation.Cubic, GridPadding.Border, false));
        var sample = new GridSampling(4, GridInterpolation.Linear, GridPadding.Zeros, false);
        Assert.Throws<InvalidDataException>(() => sample.Resolve([1, 1, 2, 2], [1, 2, 2, 3]));
        var inputs = new TensorSpec[] { new(ScalarType.Float32, [1, 1, 2, 2]), new(ScalarType.Float32, [1, 2, 2, 2]) };
        Assert.Throws<InvalidDataException>(() => new Region(inputs, [new(sample, [0, 1])], [2], 64));
        var schema = AtenOperations.Resolve("grid_sampler_3d", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, inputs,
            new(new AtenInteger("interpolation_mode", 0), new AtenInteger("padding_mode", 0), new AtenFlag("align_corners", true))));
    }

    private static byte[] Floats(params float[] numbers) => MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray();

    private static void Compare(byte[] expected, byte[] result, GridProbe probe, string path)
    {
        Assert.Equal(expected.Length, result.Length);
        var reference = MemoryMarshal.Cast<byte, float>(expected);
        var actual = MemoryMarshal.Cast<byte, float>(result);
        for (int i = 0; i < reference.Length; i++)
            Assert.True(Math.Abs(reference[i] - actual[i]) < 2e-5f,
                $"{path} {probe}, index {i}, expected {reference[i]:R}, received {actual[i]:R}.");
    }
}
