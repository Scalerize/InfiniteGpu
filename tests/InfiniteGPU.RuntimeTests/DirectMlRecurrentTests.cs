using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.TestHost;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class DirectMlRecurrentTests
{
    public static IEnumerable<object[]> Variants()
    {
        foreach (var kind in new[] { OperationKind.RNN, OperationKind.GRU, OperationKind.LSTM })
        foreach (var probe in RecurrentProbe.Cases(kind))
            yield return [kind, probe.Layout, probe.Direction, probe.Variant, probe.HalfWeights];
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void ExpandedProgramsMatchIndependentScalarRecurrences(OperationKind kind, RecurrentLayout layout,
        RecurrentDirection direction, bool variant, bool halfWeights)
    {
        var probe = new RecurrentProbe(layout, direction, variant, halfWeights);
        var program = probe.Build(kind, 6);
        var (data, expected) = RecurrentProbe.Data(program, 6, 3);
        var expanded = RegionModel.Compile(program, default, directMl: false, expandRecurrent: true);
        Assert.All(ModelProto.Parser.ParseFrom(expanded).Graph.Node, node =>
            Assert.DoesNotContain(node.OpType, new[] { "RNN", "GRU", "LSTM" }));
        Compare(program, [expected], Execute(program, data, expanded));
        VerifyHardware(program, data, [expected]);
    }

    [Theory]
    [InlineData(OperationKind.RNN, false)]
    [InlineData(OperationKind.GRU, false)]
    [InlineData(OperationKind.GRU, true)]
    [InlineData(OperationKind.LSTM, false)]
    [InlineData(OperationKind.LSTM, true)]
    public void PreservesAllOutputsOfBidirectionalSequence(OperationKind kind, bool variant)
    {
        bool lstm = kind == OperationKind.LSTM;
        var op = new RecurrentLayer(kind, 4, new(true, true, true, lstm, lstm),
            direction: RecurrentDirection.Bidirectional, batchFirst: true,
            linearBeforeReset: kind == OperationKind.GRU && variant,
            coupleInputForget: lstm && variant, clip: .45f);
        List<TensorSpec> inputs = [F(3, 5, 2), F(2, 4 * op.Gates, 2), F(2, 4 * op.Gates, 4),
            F(2, 8 * op.Gates), new(ScalarType.Int32, [3]), F(3, 2, 4)];
        if (lstm) inputs.AddRange([F(3, 2, 4), F(2, 12)]);
        RegionStep[] steps = [.. Enumerable.Range(0, op.States + 1).Select(i =>
            new RegionStep(op.Select((RecurrentOutput)i), [.. Enumerable.Range(0, inputs.Count)]))];
        var program = new Region(inputs, steps, Enumerable.Range(inputs.Count, steps.Length).ToArray(), 4 << 20);
        byte[][] data = [.. inputs.Select((spec, i) => spec.Type == ScalarType.Int32
            ? MemoryMarshal.AsBytes(new int[] { 5, 2, 4 }.AsSpan()).ToArray()
            : MemoryMarshal.AsBytes(Enumerable.Range(0, spec.Bytes / 4)
                .Select(j => ((i * 3 + j * 7) % 17 - 8) * .125f).ToArray().AsSpan()).ToArray())];
        using var baseline = OrtRegionBackend.Cpu(1).Compile(program, default);
        var expected = baseline.Run(data, default);
        byte[] dense = RegionModel.Compile(program, default, directMl: true);
        Compare(program, expected, Execute(program, data, dense));
        VerifyHardware(program, data, expected);

        static TensorSpec F(params long[] dimensions) => new(ScalarType.Float32, dimensions);
    }

    [Theory]
    [InlineData(OperationKind.RNN, false)]
    [InlineData(OperationKind.GRU, true)]
    [InlineData(OperationKind.LSTM, false)]
    public void PackedUnequalLengthsPreserveEachLayerStateAndInputOrder(OperationKind kind, bool linear)
    {
        const int layers = 2, width = 2, directions = 2, batch = 4;
        bool lstm = kind == OperationKind.LSTM;
        var op = new RecurrentLayer(kind, width, new(true, true, true, lstm, false),
            RecurrentDirection.Bidirectional, layout: RecurrentLayout.Packed, layers: layers,
            linearBeforeReset: linear);
        var inputs = new List<TensorSpec> { F(13, 3), new(ScalarType.Int64, [5]) };
        for (int i = 0; i < op.States; i++) inputs.Add(F(layers * directions, batch, width));
        for (int i = 0; i < layers; ++i)
        for (int d = 0; d < directions; ++d)
        {
            int g = op.Gates * width;
            inputs.AddRange([F(g, i == 0 ? 3 : width * directions), F(g, width), F(g), F(g)]);
        }
        RegionStep[] steps = [.. Enumerable.Range(0, op.States + 1).Select(i =>
            new RegionStep(op.Select((RecurrentOutput)i), [.. Enumerable.Range(0, inputs.Count)]))];
        var program = new Region(inputs, steps, Enumerable.Range(inputs.Count, steps.Length).ToArray(), 4 << 20);
        byte[][] data = [.. inputs.Select((spec, i) => spec.Type == ScalarType.Int64
            ? MemoryMarshal.AsBytes(new long[] { 4, 3, 3, 2, 1 }.AsSpan()).ToArray()
            : MemoryMarshal.AsBytes(Enumerable.Range(0, spec.Bytes / 4)
                .Select(j => ((i * 13 + j * 7) % 31 - 15) / 32f).ToArray().AsSpan()).ToArray())];
        using var baseline = OrtRegionBackend.Cpu(1).Compile(program, default);
        var expected = baseline.Run(data, default);
        Assert.True(RegionWork.Estimate(program, out var work) > work.MatMul);
        Assert.Equal(5L * batch * width * directions * op.Gates * 2 * (3 + width + directions * width + width),
            work.MatMul);
        Compare(program, expected, Execute(program, data, RegionModel.Compile(program, default, directMl: true)));
        VerifyHardware(program, data, expected);

        static TensorSpec F(params long[] shape) => new(ScalarType.Float32, shape);
    }

    [Fact]
    public void ExpansionNeverConsumesTheNativeBudgetOrUnrollsUnboundedLoops()
    {
        var backend = OrtRegionBackend.DirectML(0);
        using var session = new OrtRegionSession(backend, 1, 1 << 20);
        var reference = new RecurrentProbe(RecurrentLayout.Stacked, RecurrentDirection.Forward, false)
            .Build(OperationKind.LSTM, 3);
        var inputs = reference.Values.Take(reference.InputCount).ToArray();
        var tight = new Region(inputs, reference.Steps, reference.Outputs, reference.TensorBytes);
        Assert.True(backend.RequiredBytes(tight) > tight.TensorBytes);
        Assert.False(session.CanRetain(tight, default));
        Assert.Throws<RegionUnavailableException>(() => session.Compile(tight, default));
        using var cpu = OrtRegionBackend.Cpu(1).Compile(tight, default);
        Assert.Equal(0, session.CachedPrograms);
        inputs[0] = new(ScalarType.Float32, [1024, 3, 1]);
        var longSequence = new Region(inputs, reference.Steps, reference.Outputs, 32 << 20);
        Assert.False(RecurrentPlan.CanExpand(longSequence, true));
        Assert.Throws<RegionUnavailableException>(() => backend.Compile(longSequence, default));
        Assert.Throws<OperationCanceledException>(() => backend.Compile(longSequence, new(true)));
        Assert.Contains(RegionModel.Build(longSequence, default).Graph.Node, node => node.OpType == "LSTM");
    }

    private static void VerifyHardware(Region region, byte[][] data, IReadOnlyList<byte[]> expected)
    {
        foreach (var backend in RegionBackends.ForTests().Where(b => b.Target.Processor != Processor.Cpu))
        {
            using var cache = new OrtRegionSession(backend, 1, 16 << 20);
            Assert.True(cache.CanRetain(region, default));
            using var program = cache.Compile(region, default);
            var actual = program.Run(data, default);
            Assert.Equal(backend.Target, program.ObservedTarget);
            Compare(region, expected, actual);
        }
    }

    private static void Compare(Region region, IReadOnlyList<byte[]> expected, IReadOnlyList<byte[]> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < actual.Count; i++)
            Assert.True(PlacementWitness.Agrees(region.Values[region.Outputs[i]], expected[i], actual[i]),
                $"Recurrent output {i} did not match.");
    }

    private static byte[][] Execute(Region region, byte[][] data, byte[] model)
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(model, options);
        var values = new OrtValue[data.Length];
        try
        {
            for (int i = 0; i < data.Length; i++)
            {
                var spec = region.Values[i];
                var value = values[i] = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance,
                    (TensorElementType)spec.Type, spec.Dimensions.ToArray());
                if (spec.Type == ScalarType.Int32)
                    data[i].CopyTo(MemoryMarshal.AsBytes(value.GetTensorMutableDataAsSpan<int>()));
                else if (spec.Type == ScalarType.Int64)
                    data[i].CopyTo(MemoryMarshal.AsBytes(value.GetTensorMutableDataAsSpan<long>()));
                else data[i].CopyTo(MemoryMarshal.AsBytes(value.GetTensorMutableDataAsSpan<float>()));
            }
            using var run = new RunOptions();
            using var outputs = session.Run(run, session.InputNames, values, session.OutputNames);
            return [.. outputs.Select(o => MemoryMarshal.AsBytes(o.GetTensorDataAsSpan<float>()).ToArray())];
        }
        finally
        {
            foreach (var value in values) value?.Dispose();
        }
    }
}
