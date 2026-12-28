using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Attr = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class RoiSignatureTests
{
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Fact]
    public void CpuPlannerExecutesRoiFollowedByAnOperatorRequiringANewerOpset()
    {
        const int budget = 1 << 20;
        var program = new Region([new(ScalarType.Float32, [1, 1, 2, 2]), new(ScalarType.Float32, [1, 5])],
            [new(RoiPooling.Max(1, 1), [0, 1]), new(new Swish(), [2])], [3], budget);
        var calibration = RegionCalibration.Measure([new(OrtRegionBackend.Cpu(1), budget)], default, default, program);
        Assert.All(calibration.Measurements, sample => Assert.True(sample.Supported, sample.ToString()));
        var result = calibration.CreatePlanner().Execute(program,
            [Bytes(1, 2, 3, 4), Bytes(0, 0, 0, 1, 1)], default, default);
        Assert.Equal(2, result.Placements.Sum(step => step.StepCount));
        Assert.All(result.Placements, step => Assert.Equal(Processor.Cpu, step.Target.Processor));
        float actual = BitConverter.ToSingle(Assert.Single(result.Tensors));
        Assert.InRange(MathF.Abs(4 / (1 + MathF.Exp(-4)) - actual), 0, 1e-6f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeCutsKeepTheActualLengthAndCanReuseBothSessions(bool cached)
    {
        const int budget = 1 << 20;
        var program = new Region([new(ScalarType.Float32, [1, 1, 2, 2]), new(ScalarType.Float32, [1, 5])],
            [new(RoiPooling.Max(1, 1), [0, 1]), new(new Swish(), [2]),
             new(new DataSelection(OperationKind.NonZero), [3])], [4, 3], budget);
        var cpu = OrtRegionBackend.Cpu(1);
        using var session = new OrtRegionSession(cpu, 2, budget);
        using var narrow = new OrtRegionSession(cpu, 1, budget);
        Assert.True(session.CanRetain(program, default));
        Assert.False(narrow.CanRetain(program, default));
        var runtime = new RegionRuntime([cached ? (IRegionBackend)session : cpu]);
        var boxes = Bytes(0, 0, 0, 1, 1);
        foreach (int value in new[] { 0, 1, 0 })
        {
            var result = runtime.Execute(program, [Bytes(value, 0, 0, 0), boxes], new(Processor.Cpu, false), default);
            Assert.Equal(cpu.Target, result.ObservedTarget);
            Assert.Equal(new long[] { 4, value }, result.OutputDimensions[0]);
            Assert.Equal(new long[] { 1, 1, 1, 1 }, result.OutputDimensions[1]);
            Assert.Equal(new byte[4 * sizeof(long) * value], result.Tensors[0]);
            Assert.Equal(value / (1 + MathF.Exp(-value)), BitConverter.ToSingle(result.Tensors[1]), 5);
        }
        Assert.Equal(cached ? 4 : 0, session.CacheHits);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => session.Compile(program, cancel.Token));
    }

    [Fact]
    public void ManagedInputAndTwoNativeImportsKeepAnEmptyOutputEmpty()
    {
        var program = new Region([new(ScalarType.Int32, [1, 1, 2, 2]), new(ScalarType.Float32, [1, 5])],
            [new(new TensorBitCast(ScalarType.Float32), [0]), new(RoiPooling.Max(1, 1), [2, 1]),
             new(new Swish(), [3]), new(new DataSelection(OperationKind.NonZero), [4])], [5], 1 << 20);
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var result = runtime.Execute(program, [Bytes(0, 0, 0, 0), Bytes(0, 0, 0, 1, 1)], default, default);
        Assert.Equal(Processor.Cpu, result.ObservedTarget.Processor);
        Assert.Equal(new long[] { 4, 0 }, Assert.Single(result.OutputDimensions));
        Assert.Empty(Assert.Single(result.Tensors));
    }

    [Fact]
    public void CalibrationSeparatesSamplingAndReductionModes()
    {
        var probes = ProbeKind.All().Where(p => p.Operation is OperationKind.MaxRoiPool or OperationKind.RoiAlign).ToArray();
        Assert.Equal(9, probes.Distinct().Count());
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        foreach (var key in probes)
        {
            var sample = new CalibrationProbe(key, 9);
            Assert.Equal(key, ProbeKind.Of(sample.Program, Assert.Single(sample.Program.Steps)));
            var (data, reference) = sample.Data(3);
            var loaded = runtime.Execute(sample.Program, data, default, default);
            Assert.Equal(Processor.Cpu, loaded.ObservedTarget.Processor);
            SpatialNormTests.Compare(key.Operation.ToString(), reference, Assert.Single(loaded.Tensors));
        }
    }

    [Fact]
    public void CheckedGeometryAndCostAreRevalidatedForEachFrame()
    {
        var image = new TensorSpec(ScalarType.Float32, [1, 2, 4, 5]);
        var boxes = new TensorSpec(ScalarType.Float32, [1, 4]);
        var batches = new TensorSpec(ScalarType.Int64, [1]);
        Region Build(long budget) => new([image, boxes, batches],
            [new(RoiPooling.Align(2, 3), [0, 1, 2])], [3], budget);
        const long samples = 2L * 3 * 3 * 3;
        const long workspace = samples * 48;
        long minimum = image.Bytes + boxes.Bytes + batches.Bytes + 2 * 2 * 3 * sizeof(float) + workspace;
        var program = Build(minimum);
        Assert.Equal(minimum, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(minimum - 1));
        Assert.Equal(2 * (8 * samples + 6), RegionWork.Estimate(program));
        Assert.True(program.RequiresInputValidation);
        byte[][] data = [new byte[image.Bytes], Bytes(0, 0, 4, 3), BitConverter.GetBytes(0L)];
        program.ValidateIndexedInputs(data, default);
        Assert.Throws<OperationCanceledException>(() => program.ValidateIndexedInputs(data, new CancellationToken(true)));
        data[2] = BitConverter.GetBytes(1L);
        Assert.Throws<InvalidDataException>(() => program.ValidateIndexedInputs(data, default));
        data[2] = BitConverter.GetBytes(-1L);
        Assert.Throws<InvalidDataException>(() => program.ValidateIndexedInputs(data, default));
        data[2] = BitConverter.GetBytes(0L);
        data[1] = Bytes(0, 0, 100, 4);
        Assert.Throws<NotSupportedException>(() => program.ValidateIndexedInputs(data, default));
        foreach (var invalid in new[] { Bytes(1, 0, 0, 4), Bytes(0, float.NaN, 1, 4),
            Bytes(0, 0, float.MaxValue, 4), Bytes(0, 0, 1) })
        {
            data[1] = invalid;
            Assert.Throws<InvalidDataException>(() => program.ValidateIndexedInputs(data, default));
        }
        Assert.Throws<NotSupportedException>(() => new Region([image, boxes, batches],
            [new(new TensorOperation(OperationKind.Identity), [1]), new(RoiPooling.Align(), [0, 3, 2])], [4], 1 << 20));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(RoiPooling.Align(),
            [image, boxes, new(ScalarType.Int32, [1])]));
        var max = new Region([image, new(ScalarType.Float32, [1, 5])], [new(RoiPooling.Max(1, 1), [0, 1])], [2], 1024);
        foreach (float batch in new[] { -1f, 1f, .5f, float.PositiveInfinity, float.NaN })
            Assert.Throws<InvalidDataException>(() => max.ValidateIndexedInputs([data[0], Bytes(batch, 0, 0, 1, 1)], default));
    }

    [Fact]
    public void InvalidAttributesAndLegacyCoordinateModesAreRejected()
    {
        var node = new NodeProto { OpType = "RoiAlign", Input = { "x", "boxes", "ids" }, Output = { "y" } };
        Assert.False(Assert.IsType<RoiPooling>(OnnxOperations.Normalize(node, 10, 4)).HalfPixel);
        Assert.True(Assert.IsType<RoiPooling>(OnnxOperations.Normalize(node, 16, 4)).HalfPixel);
        Assert.Null(OnnxOperations.Normalize(node, 9, 4));
        Assert.Null(OnnxOperations.Normalize(node, 16, 3));
        node.Attribute.Add(Text("coordinate_transformation_mode", "half_pixel"));
        Assert.Null(OnnxOperations.Normalize(node, 15, 4));
        node.Attribute.Add(node.Attribute[0].Clone());
        Assert.Null(OnnxOperations.Normalize(node, 16, 4));
        foreach (var attribute in new[] { Text("mode", "sum"), Text("coordinate_transformation_mode", "invalid"),
            new AttributeProto { Name = "output_height", Type = Attr.Int, I = 0 },
            new AttributeProto { Name = "sampling_ratio", Type = Attr.Int, I = -1 },
            new AttributeProto { Name = "sampling_ratio", Type = Attr.Int, I = long.MaxValue },
            new AttributeProto { Name = "spatial_scale", Type = Attr.Float, F = float.PositiveInfinity },
            new AttributeProto { Name = "spatial_scale", Type = Attr.Int, I = 1 } })
        {
            node.Attribute.Clear();
            node.Attribute.Add(attribute);
            Assert.Null(OnnxOperations.Normalize(node, 22, 4));
        }
        node.OpType = "MaxRoiPool";
        node.Input.RemoveAt(2);
        node.Attribute.Clear();
        Assert.Null(OnnxOperations.Normalize(node, 22, 4));
        node.Attribute.Add(new AttributeProto { Name = "pooled_shape", Type = Attr.Ints, Ints = { 2, 1, 3 } });
        Assert.Null(OnnxOperations.Normalize(node, 22, 4));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(22)]
    public void ClippedAndRoundedBinsMatchTheOriginalMaxRoiPool(int revision)
    {
        var node = new NodeProto
        {
            OpType = "MaxRoiPool", Input = { "t0", "t1" }, Output = { "t2" },
            Attribute =
            {
                new AttributeProto { Name = "pooled_shape", Type = Attr.Ints, Ints = { 2, 3 } },
                new AttributeProto { Name = "spatial_scale", Type = Attr.Float, F = .5f }
            }
        };
        // Include both signs of a half-integer and an entirely outside box.
        float[] boxes = [1, -1, 1, 5, 5, 0, 3, 0, 10, 7, 1, -8, -8, -4, -4];
        Verify(revision, node, boxes, [], false, false, 0);
    }

    [Theory]
    [InlineData(10, null, false, 0)]
    [InlineData(10, null, true, 2)]
    [InlineData(16, null, false, 0)]
    [InlineData(16, "output_half_pixel", true, 2)]
    [InlineData(22, "half_pixel", true, 0)]
    [InlineData(22, "output_half_pixel", false, 3)]
    public void BilinearSamplingMatchesTheOriginalRoiAlign(int revision, string? coordinates, bool maximum, int ratio)
    {
        var node = new NodeProto
        {
            OpType = "RoiAlign", Input = { "t0", "t1", "t2" }, Output = { "t3" },
            Attribute =
            {
                new AttributeProto { Name = "output_height", Type = Attr.Int, I = 2 },
                new AttributeProto { Name = "output_width", Type = Attr.Int, I = 3 },
                new AttributeProto { Name = "sampling_ratio", Type = Attr.Int, I = ratio },
                new AttributeProto { Name = "spatial_scale", Type = Attr.Float, F = .5f },
                Text("mode", maximum ? "max" : "avg")
            }
        };
        if (coordinates != null) node.Attribute.Add(Text("coordinate_transformation_mode", coordinates));
        float[] boxes = [-1.5f, .5f, 7.5f, 5.5f, 1, .5f, 9.5f, 7, -8, -8, -4, -4];
        Verify(revision, node, boxes, [1, 0, 1], revision >= 16 && coordinates != "output_half_pixel", maximum, ratio);
    }

    private static AttributeProto Text(string key, string value) =>
        new() { Name = key, Type = Attr.String, S = ByteString.CopyFromUtf8(value) };

    private static void Verify(int revision, NodeProto node, float[] boxes, long[] batches, bool shift, bool maximum, int ratio)
    {
        bool align = batches.Length != 0;
        var image = Enumerable.Range(0, 80).Select(i => ((i * 13 + 19) % 31 - 17) / 8f).ToArray();
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 2, 4, 5]), new(ScalarType.Float32, [3, align ? 4 : 5])];
        byte[][] data = [Bytes(image), Bytes(boxes)];
        if (align)
        {
            inputs = [.. inputs, new(ScalarType.Int64, [3])];
            data = [.. data, MemoryMarshal.AsBytes(batches.AsSpan()).ToArray()];
        }
        int opset = Math.Max(7, revision);
        var schema = LibrarySchemas.Standard.Onnx(new("", node.OpType, opset));
        Assert.NotNull(schema);
        Assert.Equal(revision, schema.Since);
        schema.CheckCall(node.Input, node.Output, node.Attribute.Select(attribute => attribute.Name));
        var op = Assert.IsType<RoiPooling>(OnnxOperations.Normalize(node, opset, 4));
        Assert.Equal(shift, op.HalfPixel);
        Assert.Equal(align, op.Interpolated);
        Assert.Equal(maximum || !align, op.Maximum);
        var program = new Region(inputs, [new(op, align ? [0, 1, 2] : [0, 1])], [inputs.Length], 1 << 20);
        Assert.Equal(new long[] { 3, 2, 2, 3 }, program.Values[^1].Dimensions.ToArray());
        var model = RegionModel.Build(program, default);
        var emitted = Assert.Single(model.Graph.Node);
        Assert.Equal(op, OnnxOperations.Normalize(emitted, model.OpsetImport[0].Version, 4));
        model.OpsetImport[0].Version = opset;
        model.Graph.Node[0] = node;
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var original = OnnxRevisionTests.RunFloatRevision(model, program, data, options);
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var current = Assert.Single(runtime.Execute(program, data, default, default).Tensors);
        var reference = Reference(image, boxes, batches, shift, maximum, ratio);
        SpatialNormTests.Compare("submitted ROI graph", reference, original);
        SpatialNormTests.Compare("normalized ROI graph", reference, current);
    }

    // Independent scalar oracle for the 4x5 input, three rectangles and 2x3 bins above.
    private static byte[] Reference(float[] image, float[] boxes, long[] batches, bool shift, bool maximum, int ratio)
    {
        var result = new List<float>();
        bool align = batches.Length != 0;
        for (int r = 0; r < 3; ++r)
        {
            int offset = r * (align ? 4 : 5);
            int batch = align ? (int)batches[r] : (int)boxes[offset++];
            double startX = boxes[offset] / 2d;
            double startY = boxes[offset + 1] / 2d;
            double endX = boxes[offset + 2] / 2d;
            double endY = boxes[offset + 3] / 2d;
            for (int channel = 0; channel < 2; ++channel)
            for (int row = 0; row < 2; ++row)
            for (int column = 0; column < 3; ++column)
            {
                double Pixel(int y, int x) => image[(2 * batch + channel) * 20 + 5 * y + x];
                if (!align)
                {
                    static int Round(double x) => (int)Math.Round(x, MidpointRounding.AwayFromZero);
                    int left = Round(startX), top = Round(startY);
                    double w = (Round(endX) - left + 1) / 3d, h = (Round(endY) - top + 1) / 2d;
                    var pixels = from y in Enumerable.Range(0, 4)
                                 from x in Enumerable.Range(0, 5)
                                 where x >= left + Math.Floor(column * w) && x < left + Math.Ceiling((column + 1) * w)
                                    && y >= top + Math.Floor(row * h) && y < top + Math.Ceiling((row + 1) * h)
                                 select Pixel(y, x);
                    result.Add((float)pixels.DefaultIfEmpty().Max());
                    continue;
                }

                double binX = Math.Max(shift ? 0 : 1, endX - startX) / 3;
                double binY = Math.Max(shift ? 0 : 1, endY - startY) / 2;
                int nx = ratio == 0 ? (int)Math.Ceiling(binX) : ratio;
                int ny = ratio == 0 ? (int)Math.Ceiling(binY) : ratio;
                var samples = new List<double>();
                for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    double y = startY + (row + (j + .5) / ny) * binY - (shift ? .5 : 0);
                    double x = startX + (column + (i + .5) / nx) * binX - (shift ? .5 : 0);
                    if (y is < -1 or > 4 || x is < -1 or > 5)
                    {
                        samples.Add(0);
                        continue;
                    }
                    x = Math.Clamp(x, 0, 4);
                    y = Math.Clamp(y, 0, 3);
                    int x0 = (int)x, y0 = (int)y;
                    for (int v = 0; v <= 1; v++)
                    for (int u = 0; u <= 1; u++)
                        samples.Add(Pixel(Math.Min(y0 + v, 3), Math.Min(x0 + u, 4)) *
                            (1 - Math.Abs(x0 + u - x)) * (1 - Math.Abs(y0 + v - y)));
                }
                result.Add((float)(maximum ? samples.Max() : samples.Sum() / (nx * ny)));
            }
        }
        return Bytes([.. result]);
    }
}
