using System.Collections.Immutable;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class SelectionTests
{
    private const int Budget = 1 << 20;
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Indices(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static readonly IRegionBackend Cpu = OrtRegionBackend.Cpu(1);

    [Fact]
    public void EmptyAndDenseCoordinatesRetainTheirOwnShapeThroughACachedProgram()
    {
        var selection = new DataSelection(OperationKind.NonZero);
        var region = new Region([new(ScalarType.Float32, [2, 3])], [new(selection, [0])], [1], Budget);
        Assert.Equal(24 + 2 * 96, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => new Region([region.Values[0]], region.Steps, [1], region.TensorBytes - 1));
        using var session = new OrtRegionSession(OrtRegionBackend.Cpu(1), 2, Budget);
        var runtime = new RegionRuntime([session]);
        var first = runtime.Execute(region, [Floats(0, 0, 0, 0, 0, 0)], default, default);
        Port(first, 0, [2, 0], []);
        var next = runtime.Execute(region, [Floats(0, 3, 0, 5, 0, -4)], default, default);
        Port(next, 0, [2, 3], Indices(0, 1, 1, 1, 0, 2));
        Assert.Equal(48, Assert.Single(next.Placements).OutputBytes);
        var last = runtime.Execute(region, [Floats(1, 2, 3, 4, 5, 6)], default, default);
        Port(last, 0, [2, 6], Indices(0, 0, 0, 1, 1, 1, 0, 1, 2, 0, 1, 2));
        Assert.Equal(2, session.CacheHits);
        Port(first, 0, [2, 0], []);
        Assert.Throws<InvalidDataException>(() => new Region([region.Values[1]], [new(selection, [0])], [1], Budget));
        Assert.Throws<InvalidDataException>(() => new Region([region.Values[0]],
            [new(selection, [0]), new(selection, [1])], [1, 2], Budget));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShortMasksAndZeroRowsUseTheActualCompressedWidth(bool flatten)
    {
        var selection = new DataSelection(OperationKind.Compress, flatten ? null : -1);
        var region = new Region([new(ScalarType.Float32, [2, 3]), new(ScalarType.Bool, [2])],
            [new(selection, [0, 1])], [2], Budget);
        var planner = RegionCalibration.Measure([new(Cpu, Budget)], default, default, region).CreatePlanner();
        byte[] source = Floats(1, 2, 3, 4, 5, 6);
        var one = planner.Execute(region, [source, [0, 1]], default, default);
        Port(one, 0, flatten ? [1] : [2, 1], flatten ? Floats(2) : Floats(2, 5));
        var none = planner.Execute(region, [source, [0, 0]], default, default);
        Port(none, 0, flatten ? [0] : [2, 0], []);
        Assert.Equal(0, Assert.Single(none.Placements).OutputBytes);
        Assert.Throws<InvalidDataException>(() => planner.Execute(region, [source, [1, 2]], default, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OneUniqueInvocationKeepsItsFourProjectionsTogether(bool sorted)
    {
        var node = new NodeProto
        {
            OpType = "Unique", Input = { "input" }, Output = { "values", "positions", "map", "counts" },
            Attribute =
            {
                new AttributeProto { Name = "axis", Type = Attr.Int, I = -2 },
                new AttributeProto { Name = "sorted", Type = Attr.Int, I = sorted ? 1 : 0 }
            }
        };
        var steps = Enumerable.Range(0, 4).Select(i => new RegionStep(
            Assert.IsType<DataSelection>(OnnxOperations.Normalize(node, 11, 2, output: i)), [0])).ToArray();
        // Output order is independent of projection order.
        var region = new Region([new(ScalarType.Float32, [4, 2])], steps, [4, 3, 2, 1], Budget);
        Assert.Equal(4, Assert.Single(RegionModel.Build(region, default).Graph.Node).Output.Count);
        var planner = RegionCalibration.Measure([new(Cpu, Budget)], default, default, region).CreatePlanner();
        var result = planner.Execute(region, [Floats(4, 1, 2, 1, 4, 1, 4, 1)], default, default);
        Assert.Single(result.Placements);
        Port(result, 0, [2], sorted ? Indices(1, 3) : Indices(3, 1));
        Port(result, 1, [4], sorted ? Indices(1, 0, 1, 1) : Indices(0, 1, 0, 0));
        Port(result, 2, [2], sorted ? Indices(1, 0) : Indices(0, 1));
        Port(result, 3, [2, 2], sorted ? Floats(2, 1, 4, 1) : Floats(4, 1, 2, 1));
        Assert.Equal(80, Assert.Single(result.Placements).OutputBytes);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public void DynamicDetectionSuppressesOverlapsAndHonorsTheCurrentLimit(int revision)
    {
        var node = new NodeProto
        {
            OpType = "NonMaxSuppression", Input = { "boxes", "scores", "limit", "iou", "score" },
            Output = { "selected" }
        };
        var op = Assert.IsType<DataSelection>(OnnxOperations.Normalize(node, revision, 3));
        var region = new Region([new(ScalarType.Float32, [1, 3, 4]), new(ScalarType.Float32, [1, 1, 3]),
            new(ScalarType.Int64, []), new(ScalarType.Float32, []), new(ScalarType.Float32, [])],
            [new(op, [0, 1, 2, 3, 4])], [5], Budget);
        var planner = RegionCalibration.Measure([new(Cpu, Budget)], default, default, region).CreatePlanner();
        byte[] boxes = Floats(0, 0, 2, 2, 0, 0, 2, 2, 5, 5, 7, 7);
        byte[] scores = Floats(.8f, .9f, .5f);
        RegionResult Run(int limit, float floor) => planner.Execute(region,
            [boxes, scores, Indices(limit), Floats(.5f), Floats(floor)], default, default);
        Port(Run(3, 0), 0, [2, 3], Indices(0, 0, 1, 0, 0, 2));
        Port(Run(1, 0), 0, [1, 3], Indices(0, 0, 1));
        Port(Run(0, 0), 0, [0, 3], []);
        Port(Run(3, .95f), 0, [0, 3], []);
        node.Input.Clear();
        node.Input.Add("boxes");
        node.Input.Add("scores");
        var defaults = Assert.IsType<DataSelection>(OnnxOperations.Normalize(node, revision, 3));
        var empty = new Region([region.Values[0], region.Values[1]], [new(defaults, [0, 1])], [2], Budget);
        Port(new RegionRuntime([Cpu]).Execute(empty, [boxes, scores], default, default), 0, [0, 3], []);
    }

    [Fact]
    public void AResultRequiresItsOwnShapeWithinTheReservedEnvelope()
    {
        var op = new DataSelection(OperationKind.NonZero);
        var region = new Region([new(ScalarType.Float32, [2, 3])], [new(op, [0])], [1], Budget);
        Reject(region, [new byte[16]], []);
        Reject(region, [new byte[16]], [[1, 2]]);
        Reject(region, [new byte[16]], [[2, -1]]);
        Reject(region, [new byte[16]], [[2, 7]]);
        Reject(region, [new byte[16]], [[2, 1, 1]]);
        Reject(region, [new byte[24]], [[2, 1]]);
        var unique = new Region([new(ScalarType.Float32, [6])],
            [new(new DataSelection(OperationKind.Unique), [0]),
             new(new DataSelection(OperationKind.Unique, projection: 3), [0])], [1, 2], Budget);
        Reject(unique, [new byte[12], new byte[16]], [[3], [2]]);
        var oversized = new TensorSpec(ScalarType.Float32, [64, 1 << 22]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [oversized]));
        Assert.Null(OnnxOperations.Normalize(new NodeProto
            { OpType = "NonZero", Input = { "x" }, Output = { "y" } }, 13, 0));

        static void Reject(Region program, ImmutableArray<byte[]> data, ImmutableArray<ImmutableArray<long>> shape)
        {
            using var invalid = new InvalidOutput(data, shape);
            Assert.Throws<InvalidDataException>(() => program.RunChecked(invalid, [new byte[24]], default, out _));
        }
    }

    private sealed class InvalidOutput(ImmutableArray<byte[]> data, ImmutableArray<ImmutableArray<long>> shapes)
        : ICompiledRegion
    {
        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken cancellation) => data;
        public ImmutableArray<byte[]> RunWithDimensions(IReadOnlyList<byte[]> inputs, CancellationToken cancellation,
            out ImmutableArray<ImmutableArray<long>> dimensions)
        {
            dimensions = shapes;
            return data;
        }
        public void Dispose() { }
    }

    private static void Port(RegionResult result, int output, long[] shape, byte[] bytes)
    {
        Assert.Equal(shape, result.OutputDimensions[output].ToArray());
        Assert.Equal(bytes, result.Tensors[output]);
    }
}
