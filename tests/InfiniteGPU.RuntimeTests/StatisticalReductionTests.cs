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

public sealed class StatisticalReductionTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.ReduceAll, ScalarType.Float32)]
    [InlineData(OperationKind.ReduceAll, ScalarType.Bool)]
    [InlineData(OperationKind.ReduceAny, ScalarType.Float32)]
    [InlineData(OperationKind.ReduceAny, ScalarType.Bool)]
    [InlineData(OperationKind.NaNSum, ScalarType.Float32)]
    [InlineData(OperationKind.NaNMean, ScalarType.Float32)]
    [InlineData(OperationKind.Variance, ScalarType.Float32)]
    [InlineData(OperationKind.StandardDeviation, ScalarType.Float32)]
    public void ReduceNoncontiguousAxesOnCalibratedBackends(OperationKind kind, ScalarType type)
    {
        float[] values = [0, -0f, 1, 2, 1, -3, 0, 0, 3, 4, -2, 0];
        bool centered = kind is OperationKind.StandardDeviation or OperationKind.Variance;
        var stats = new StatisticalReduction(kind, [0, -1], true, centered ? 1 : 0);
        Region Build(long budget) => new([new(type, [2, 3, 2])], [new(stats, [0])], [1], budget);
        var region = Build(4096);
        Assert.Equal(new long[] { 1, 3, 1 }, region.Values[^1].Dimensions.ToArray());
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        Assert.Equal(region.TensorBytes, Build(region.TensorBytes).TensorBytes);
        var bytes = RegionModel.Compile(region, default);
        var graph = ModelProto.Parser.ParseFrom(bytes).Graph;
        Assert.DoesNotContain(graph.Node, node => node.OpType == kind.ToString());
        PortableRoundTrip.Check(region, bytes);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(bytes, default));
        Assert.Null(OperationNames.Onnx("", kind.ToString()));

        byte[] source = type == ScalarType.Bool ? values.Select(v => v == 0 ? (byte)0 : (byte)1).ToArray() : Data(values);
        Verify(OrtRegionBackend.Cpu(1), default);
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is { } adapter)
            Verify(OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture)),
                new(Processor.Gpu, true));

        void Verify(IRegionBackend backend, ExecutionPolicy policy)
        {
            var calibration = RegionCalibration.Measure([new(backend, 8 << 20)], policy, default, region);
            Assert.Equal(2, calibration.Measurements.Length);
            if (backend.Target.Processor == Processor.Gpu && calibration.Measurements.Any(p => !p.Supported))
            {
                log.WriteLine("{0}({1}) was excluded by strict GPU probes.", kind, type);
                return;
            }
            Assert.All(calibration.Measurements, p => Assert.True(p.Supported));
            var result = calibration.CreatePlanner().Execute(region, [source], policy, default);
            Assert.Equal(backend.Target, result.Target);
            var tensor = Assert.Single(result.Tensors);
            if (stats.Logical)
                Assert.Equal(new byte[] { 0, 1, (byte)(kind == OperationKind.ReduceAll ? 0 : 1) }, tensor);
            else
            {
                var actual = MemoryMarshal.Cast<byte, float>(tensor);
                Assert.Equal(3, actual.Length);
                for (int j = 0; j < actual.Length; j++)
                {
                    var row = new double[] { values[2 * j], values[2 * j + 1], values[2 * j + 6], values[2 * j + 7] };
                    double variance = row.Sum(x => (x - row.Average()) * (x - row.Average())) / 3;
                    double expected = kind switch
                    {
                        OperationKind.Variance => variance,
                        OperationKind.StandardDeviation => Math.Sqrt(variance),
                        OperationKind.NaNSum => row.Sum(),
                        _ => row.Average()
                    };
                    Assert.InRange(Math.Abs(actual[j] - expected), 0, 1e-5);
                }
            }
            log.WriteLine("{0}({1}) · 3 values verified on {2}.", kind, type, backend.Target);
        }
    }

    [Fact]
    public void TruthNaNAndCenteredDifferencesRetainTheirSemantics()
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        float nan = float.NaN, inf = float.PositiveInfinity;
        float[] x = [nan, nan, 0, -0f, 3, nan, nan, inf, inf, -inf, 16_777_216, 16_777_218];
        var all = new StatisticalReduction(OperationKind.ReduceAll, [1], false);
        Assert.Equal(new byte[] { 1, 0, 1, 1, 1, 1 }, Run(all));
        Assert.Equal(new byte[] { 1, 0, 1, 1, 1, 1 }, Run(new(OperationKind.ReduceAny, [1], false)));
        Assert.Equal(new byte[] { 1, 1, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1 },
            Run(new(OperationKind.ReduceAll, [], false, elementwise: true)));
        Assert.Equal(new byte[] { 0 }, Run(new(OperationKind.ReduceAll, [], false)));
        Check(OperationKind.NaNSum, [0, 0, 3, inf, nan, 33_554_432]);
        Check(OperationKind.NaNMean, [nan, 0, 3, inf, nan, 16_777_216]);
        Check(OperationKind.StandardDeviation, [nan, 0, nan, nan, nan, 1]);
        Check(OperationKind.Variance, [nan, 0, nan, nan, nan, 1]);

        byte[] Run(StatisticalReduction op)
        {
            var region = new Region([new(ScalarType.Float32, [6, 2])], [new(op, [0])], [1], 4096);
            return Assert.Single(runtime.Execute(region, [Data(x)], default, default).Tensors);
        }

        void Check(OperationKind kind, float[] expected)
        {
            var actual = MemoryMarshal.Cast<byte, float>(Run(new(kind, [1], false))).ToArray();
            Assert.Equal(expected, actual);
        }
    }

    [Theory]
    [InlineData("std_mean", OperationKind.StandardDeviation, 2f)]
    [InlineData("var_mean", OperationKind.Variance, 4f)]
    public void PairedMomentsRetainTheWideMeanAndRejectUnverifiableInputs(string name, OperationKind kind, float spread)
    {
        var source = new TensorSpec(ScalarType.Float32, [2, 3]);
        var schema = AtenOperations.Resolve(name, "dim")!;
        var options = new AtenArguments(new AtenIntegers("dim", [1]));
        var first = AtenOperations.BindCall(schema, [source], options);
        var second = AtenOperations.BindCall(schema, [source], options, output: 1);
        Assert.False(Assert.IsType<StatisticalReduction>(first.Operation).ReturnMean);
        Assert.True(Assert.IsType<StatisticalReduction>(second.Operation).ReturnMean);
        Assert.Equal(kind, first.Operation.Kind);
        Assert.Equal(kind, second.Operation.Kind);
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [source], options, output: 2));
        Assert.Null(AtenOperations.Kind(AtenOperations.Resolve(name, "names_dim")!));

        Region Build(long budget) => new([source], [new(first.Operation, [0]), new(second.Operation, [0])], [1, 2], budget);
        // 24 input bytes, 16 output bytes, 224 for the spread and 16 for squeezing its FP64 mean.
        var program = Build(280);
        Assert.Equal(280, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(279));
        Assert.Throws<NotSupportedException>(() => new Region([source],
            [new(new TensorOperation(OperationKind.Abs), [0]), new(second.Operation, [1])], [2], 4096));
        foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0f })
            Assert.Throws<NotSupportedException>(() => program.ValidateIndexedInputs([Data([1, 1, 1, 1, 1, invalid])], default));
        var graph = RegionModel.Compile(program, default);
        Assert.True(program.IsPairedMean(1));
        Assert.Single(ModelProto.Parser.ParseFrom(graph).Graph.Node, node => node.OpType == "ReduceMean");
        PortableRoundTrip.Check(program, graph);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(graph, default));
        var bytes = Data([float.MaxValue, float.MaxValue, float.MaxValue, 0, 2, 4]);
        var backend = OrtRegionBackend.Cpu(1);
        var calibration = RegionCalibration.Measure([new(backend, 8 << 20)], default, default, program);
        Assert.Equal(4, calibration.Measurements.Length);
        Assert.All(calibration.Measurements, p => Assert.True(p.Supported));
        var outputs = calibration.CreatePlanner().Execute(program, [bytes], default, default).Tensors;
        Assert.Equal(Data([0, spread]), outputs[0]);
        Assert.Equal(Data([float.MaxValue, 2]), outputs[1]);
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is { } adapter)
        {
            var accelerator = OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture));
            var strict = new ExecutionPolicy(Processor.Gpu, true);
            var checks = RegionCalibration.Measure([new(accelerator, 8 << 20)], strict, default, program);
            Assert.Equal(4, checks.Measurements.Length);
            int supported = checks.Measurements.Count(m => m.Supported);
            log.WriteLine("{0} · {1}/4 strict DirectML probes accepted.", name, supported);
            if (supported == 4)
            {
                var placed = checks.CreatePlanner().Execute(program, [bytes], strict, default);
                Assert.Equal(accelerator.Target, placed.Target);
                Assert.Equal(outputs[0], placed.Tensors[0]);
                Assert.Equal(outputs[1], placed.Tensors[1]);
            }
        }
        var meanOnly = new Region([source], [new(second.Operation, [0])], [1], 104);
        Assert.Equal(104, meanOnly.TensorBytes);
        Assert.False(meanOnly.IsPairedMean(0));
        var spreadOnly = new Region([source], [new(first.Operation, [0])], [1], 256);
        Assert.True(program.TensorBytes < meanOnly.TensorBytes + spreadOnly.TensorBytes - source.Bytes);
        Assert.True(RegionWork.Estimate(program) < RegionWork.Estimate(meanOnly) + RegionWork.Estimate(spreadOnly));
        using var session = backend.Compile(meanOnly, default);
        Assert.Equal(outputs[1], Assert.Single(session.Run([bytes], default)));

        var separate = new Region([source, source], [new(first.Operation, [0]), new(second.Operation, [1])], [2, 3], 512);
        Assert.False(separate.IsPairedMean(1));
        var altered = new StatisticalReduction(kind, [1], false, correction: 0, returnMean: true);
        var different = new Region([source], [new(first.Operation, [0]), new(altered, [0])], [1, 2], 512);
        Assert.False(different.IsPairedMean(1));
    }

    [Fact]
    public void InvalidTypesAxesAndDegreesOfFreedomFailBeforeProviderSelection()
    {
        var source = new TensorSpec(ScalarType.Float32, [2, 3]);
        var mask = new TensorSpec(ScalarType.Bool, [2, 3]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new StatisticalReduction(
            OperationKind.Variance, [1], false, 3), [source]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new StatisticalReduction(
            OperationKind.NaNSum, [-1, 1], false), [source]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new StatisticalReduction(
            OperationKind.NaNMean, [], false), [mask]));
        Assert.Throws<InvalidDataException>(() => new StatisticalReduction(OperationKind.Variance, [1], false, double.NaN));
        Assert.Throws<InvalidDataException>(() => new StatisticalReduction(OperationKind.ReduceAll, [1], false, 1));
        Assert.Throws<InvalidDataException>(() => new StatisticalReduction(OperationKind.NaNSum, [], false, elementwise: true));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(
            AtenOperations.Resolve("_is_any_true", "")!, [source], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(
            AtenOperations.Resolve("any", "dim")!, [source], new(new AtenInteger("dim", -3))));
    }

    private static byte[] Data(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
