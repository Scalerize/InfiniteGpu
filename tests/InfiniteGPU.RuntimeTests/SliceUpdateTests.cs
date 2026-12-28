using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SliceUpdateTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(true, true, 104)]
    [InlineData(true, false, 112)]
    [InlineData(false, true, 184)]
    [InlineData(false, false, 192)]
    public void UpdatesUseOneCoordinatePerRowAndChargeTheZeroBaseAndTransposes(bool select, bool gradient, int bytes)
    {
        string name = (select ? "select" : "slice") + (gradient ? "_backward" : "_scatter");
        var schema = AtenOperations.Resolve(name, "")!;
        var args = new List<AtenArgument> { new AtenInteger("dim", -1) };
        if (gradient) args.Add(new AtenIntegers("input_sizes", [2, 3]));
        if (select)
            args.Add(new AtenInteger("index", -2));
        else
        {
            args.Add(new AtenInteger("start", -5));
            args.Add(new AtenInteger("end", 40));
            args.Add(new AtenInteger("step", 2));
        }
        var updates = select ? Fp(2) : Fp(2, 2);
        TensorSpec[] inputs = gradient ? [updates] : [Fp(2, 3), updates];
        var descriptor = Assert.IsType<SliceUpdate>(AtenOperations.Bind(schema, inputs, new([.. args])));
        Region Build(long budget) => new(inputs, [new(descriptor, [.. Enumerable.Range(0, inputs.Length)])],
            [inputs.Length], budget);
        var region = Build(bytes);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        var graph = RegionModel.Compile(region, default);
        var nodes = ModelProto.Parser.ParseFrom(graph).Graph.Node;
        Assert.Single(nodes, n => n.OpType == "ScatterND");
        Assert.Equal(gradient, nodes.Any(n => n.OpType == "ConstantOfShape"));
        Assert.Equal(!select, nodes.Any(n => n.OpType == "Range"));
        Assert.DoesNotContain(nodes, n => n.OpType == "Expand");
        PortableRoundTrip.Check(region, graph);
        var x = Bytes(1, 2, 3, 4, 5, 6);
        var patch = select ? Bytes(-1, -2) : Bytes(-1, -2, -3, -4);
        byte[][] data = gradient ? [patch] : [x, patch];
        var expected = select
            ? gradient ? Bytes(0, -1, 0, 0, -2, 0) : Bytes(1, -1, 3, 4, -2, 6)
            : gradient ? Bytes(-1, 0, -2, -3, 0, -4) : Bytes(-1, 2, -2, -3, 5, -4);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default).Tensors;
        Assert.Equal(expected, Assert.Single(result));
        Assert.Equal(Bytes(1, 2, 3, 4, 5, 6), x);
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Fact]
    public void InvalidCoordinatesEmptySlicesAndBroadcastsAreRefused()
    {
        var row = AtenOperations.Resolve("select_scatter", "")!;
        var args = new AtenArguments(new AtenInteger("dim", 1), new AtenInteger("index", 1));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(row, [Fp(2, 3), Fp(2, 1)], args));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(row, [Fp(2, 1), Fp(2)], args));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(row, [Fp(2, 3), Fp(2)],
            new(new AtenInteger("dim", 1), new AtenInteger("index", -4))));
        var slice = AtenOperations.Resolve("slice_scatter", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(slice, [Fp(2, 3), Fp(1, 3)], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(slice, [Fp(2, 3), Fp(2, 1)],
            new(new AtenInteger("dim", 1), new AtenInteger("start", 2), new AtenInteger("end", 2))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(slice, [Fp(2, 3), Fp(2, 3)],
            new(new AtenInteger("step", -1))));
        var bounded = new SliceUpdate(new(1, [0], [long.MaxValue], [0], [1]), [1 << 28], true);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(bounded, [Fp(1 << 28)]));
    }

    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
