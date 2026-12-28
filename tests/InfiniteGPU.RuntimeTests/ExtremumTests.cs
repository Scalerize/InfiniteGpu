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

public sealed class ExtremumTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(true, true, 152)]
    [InlineData(true, false, 184)]
    [InlineData(false, true, 152)]
    [InlineData(false, false, 184)]
    public void ValueAndIndexShareTheFirstPositionAndKeepTheSourceBits(bool minimum, bool keep, long budget)
    {
        var source = new TensorSpec(ScalarType.Float32, [2, 4]);
        var schema = AtenOperations.Resolve(minimum ? "min" : "max", "dim")!;
        var parameters = new AtenArguments(new AtenInteger("dim", -1), new AtenFlag("keepdim", keep));
        var value = AtenOperations.BindCall(schema, [source], parameters);
        var index = AtenOperations.BindCall(schema, [source], parameters, output: 1);
        Assert.Equal(ScalarType.Float32, value.Result.Type);
        Assert.Equal(ScalarType.Int64, index.Result.Type);
        Assert.Equal(keep ? new long[] { 2, 1 } : [2], value.Result.Dimensions.ToArray());
        Assert.Equal(value.Result.Dimensions.ToArray(), index.Result.Dimensions.ToArray());
        Region Build(long limit) => new([source], [new(value.Operation, [0]), new(index.Operation, [0])], [1, 2], limit);
        var program = Build(budget);
        Assert.True(program.IsPairedExtremum(1));
        Assert.Equal(budget, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(budget - 1));
        Assert.Throws<NotSupportedException>(() => RegionPlanner.SplitForPorts(program, 1, default));
        var portable = RegionModel.Compile(program, default);
        var graph = ModelProto.Parser.ParseFrom(portable).Graph;
        Assert.Single(graph.Node, node => node.OpType == "IsNaN");
        Assert.Single(graph.Node, node => node.OpType == "GatherElements");
        PortableRoundTrip.Check(program, portable);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(portable, default));

        var data = Bytes([-0f, 0f, 0f, -0f, float.PositiveInfinity, float.NaN, float.NegativeInfinity, float.NaN]);
        var normal = Bytes([2, 3, 5, 5, -4, 6, 2, -4]);
        var expectedNumbers = Bytes(minimum ? [2, -4] : [5, 6]);
        var expectedIndices = Indices(minimum ? [0, 0] : [2, 1]);
        var cpu = OrtRegionBackend.Cpu(1);
        using var session = cpu.Compile(program, default);
        var first = session.Run([data], default);
        Assert.Equal(Bytes([-0f, float.NaN]), first[0]);
        Assert.Equal(Indices([0, 1]), first[1]);
        var second = session.Run([normal], default);
        Assert.Equal(expectedNumbers, second[0]);
        Assert.Equal(expectedIndices, second[1]);

        var single = new Region([source], [new(value.Operation, [0])], [1], budget);
        var other = new Region([source], [new(index.Operation, [0])], [1], 144);
        Assert.False(single.IsPairedExtremum(0));
        Assert.Equal(budget, single.TensorBytes);
        Assert.True(RegionWork.Estimate(program) < RegionWork.Estimate(single) + RegionWork.Estimate(other));
        using var separate = cpu.Compile(single, default);
        Assert.Equal(first[0], Assert.Single(separate.Run([data], default)));
        var distinct = new Region([source, source], [new(value.Operation, [0]), new(index.Operation, [1])], [2, 3], 512);
        Assert.False(distinct.IsPairedExtremum(1));
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is not { } adapter) return;
        var gpu = OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture));
        var policy = new ExecutionPolicy(Processor.Gpu, true);
        var checks = RegionCalibration.Measure([new(gpu, 8 << 20)], policy, default, program);
        Assert.Equal(4, checks.Measurements.Length);
        int supported = checks.Measurements.Count(m => m.Supported);
        log.WriteLine("Extrema · {0}/4 strict DirectML probes accepted.", supported);
        if (supported != 4) return;
        var planner = checks.CreatePlanner();
        var actual = planner.Execute(program, [normal], policy, default);
        Assert.Equal(gpu.Target, actual.Target);
        Assert.Equal(expectedNumbers, actual.Tensors[0]);
        Assert.Equal(expectedIndices, actual.Tensors[1]);
        actual = planner.Execute(program, [data], policy, default);
        Assert.Equal(gpu.Target, actual.Target);
        Assert.Equal(int.MinValue, BitConverter.ToInt32(actual.Tensors[0], 0));
        Assert.True(float.IsNaN(BitConverter.ToSingle(actual.Tensors[0], 4)));
        Assert.Equal(Indices([0, 1]), actual.Tensors[1]);
        log.WriteLine("Extrema · 8 values and indices verified on strict DirectML.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FlattenedMinAndMaxKeepTheRequestedRankAndIndependentStorage(bool keep)
    {
        var input = new TensorSpec(ScalarType.Float32, [2, 2, 2]);
        var schema = AtenOperations.Resolve("aminmax", "")!;
        var options = new AtenArguments(new AtenFlag("keepdim", keep));
        var min = AtenOperations.BindCall(schema, [input], options);
        var max = AtenOperations.BindCall(schema, [input], options, output: 1);
        var program = new Region([input], [new(min.Operation, [0]), new(max.Operation, [0])], [1, 2], 1024);
        Assert.Equal(keep ? new long[] { 1, 1, 1 } : [], min.Result.Dimensions.ToArray());
        Assert.Equal(min.Result.Dimensions.ToArray(), max.Result.Dimensions.ToArray());
        Assert.False(program.IsPairedExtremum(1));
        using var cpu = OrtRegionBackend.Cpu(1).Compile(program, default);
        var output = cpu.Run([Bytes([3, -4, 12, 12, -32, 0, 12, 7])], default);
        Assert.Equal(Bytes([-32]), output[0]);
        Assert.Equal(Bytes([12]), output[1]);
        foreach (float invalid in new[] { -0f, float.NaN, float.PositiveInfinity })
            Assert.Throws<NotSupportedException>(() =>
                program.ValidateIndexedInputs([Bytes([1, 2, 3, 4, 5, 6, 7, invalid])], default));
        var global = AtenOperations.Resolve("_aminmax", "")!;
        var perAxis = AtenOperations.Resolve("_aminmax", "dim")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(global, [input], options));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(perAxis, [input], new()));
        for (int port = 0; port < 2; ++port)
        {
            var axis = new AtenArguments(new AtenInteger("dim", -2), new AtenFlag("keepdim", keep));
            Assert.Equal(AtenOperations.BindCall(schema, [input], axis, output: port).Operation,
                AtenOperations.BindCall(perAxis, [input], axis, output: port).Operation);
            Assert.Equal(AtenOperations.BindCall(schema, [input], new(), output: port).Operation,
                AtenOperations.BindCall(global, [input], new(), output: port).Operation);
        }
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [input], options, output: 2));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [input], new(new AtenInteger("dim", 3))));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void ScalarExtremaKeepTheScalarLayoutAndUseBoundedIndexArithmetic(int dim)
    {
        var scalar = new TensorSpec(ScalarType.Float32, []);
        var schema = AtenOperations.Resolve("max", "dim")!;
        var options = new AtenArguments(new AtenInteger("dim", dim), new AtenFlag("keepdim", true));
        var value = AtenOperations.BindCall(schema, [scalar], options);
        var index = AtenOperations.BindCall(schema, [scalar], options, output: 1);
        Assert.Empty(value.Result.Dimensions);
        Assert.Empty(index.Result.Dimensions);
        var program = new Region([scalar], [new(value.Operation, [0]), new(index.Operation, [0])], [1, 2], 256);
        using var session = OrtRegionBackend.Cpu(1).Compile(program, default);
        var actual = session.Run([Bytes([-0f])], default);
        Assert.Equal(Bytes([-0f]), actual[0]);
        Assert.Equal(Indices([0]), actual[1]);
        var wide = new ExtremumValue(false, 0, true);
        Assert.True(wide.Workspace(int.MaxValue - 3, 4, 1, false) > int.MaxValue);
        Assert.Throws<InvalidDataException>(() => wide.Workspace(int.MaxValue - 3, 1 << 30, 2, false));
    }

    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Indices(long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
