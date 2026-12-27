using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class AutomaticBatchTests(ITestOutputHelper log)
{
    private static readonly OnnxCompilationDto Limits = new(64 << 20, 32)
        { MaxAutoMicroBatches = 4, MaxStageRuns = 32 };
    private static readonly StageCapacityDto[] Devices = Enumerable.Repeat(
        new StageCapacityDto(64 << 20, 1L << 30), 3).ToArray();

    [Theory]
    [InlineData(12, 3)]
    [InlineData(14, 3)]
    public void AutomaticSlicesPreserveOrderAndPeak(int rows, int expected)
    {
        var model = Chain(5).ToByteArray();
        var values = Enumerable.Range(0, rows * 64).Select(i => (float)i - 7).ToArray();
        var inputs = new[] { Input("x0", values, rows, 64) };
        var stages = Compiler.CompileSource(model, inputs, 0, null, 0, default, 1, Devices, Limits).ToArray();
        Assert.Equal(expected, Assert.Single(stages).MicroBatchCount);
        var full = Inference.Run(model, inputs)["x5"].AsTensor<float>().ToArray();
        var combined = Enumerable.Range(0, expected).SelectMany(index =>
            Inference.Compare(model, stages, InferenceTensors.Slice(inputs, index, expected).ToArray())["x5"]
                .AsTensor<float>().ToArray());
        Assert.Equal(full, combined);
        Assert.True(stages[0].EstimatedMemoryBytes < Assert.Single(Compiler.Compile(model, inputs, 64 << 20)).EstimatedMemoryBytes);
    }

    [Fact]
    public void EmptyCapacitySnapshotCannotFallBackToLocalResources()
    {
        var source = Chain(1).ToByteArray();
        var inputs = new[] { Input("x0", new float[64], 1, 64) };
        CompiledOnnxStage[] Plan(StageCapacityDto[]? devices) =>
            Compiler.CompileSource(source, inputs, 1 << 20, null, 0, default, 1, devices, null).ToArray();
        Assert.Single(Plan(null));
        Assert.Single(Plan(Devices));
        Assert.Throws<InvalidOperationException>(() => Plan([]));
        Assert.Throws<ArgumentException>(() => Plan([null!]));
        Assert.Throws<ArgumentException>(() => Plan([new StageCapacityDto(0, 1 << 30)]));
    }

    [Fact]
    public void ExplicitSettingsAndMissingServerGrantsStayExact()
    {
        var bytes = Chain(4).ToByteArray();
        var feeds = new[] { Input("x0", new float[64 * 8], 8, 64) };
        void Check(OnnxCompilationDto? grant, int expected, int batches = 1, int stages = 0)
        {
            var plan = Compiler.CompileSource(bytes, feeds, 0, null, stages, default, batches, Devices, grant).ToArray();
            Assert.All(plan, stage => Assert.Equal(expected, stage.MicroBatchCount));
            if (stages > 0) Assert.Equal(stages, plan.Length);
        }
        Check(null, 1);
        Check(Limits with { MaxStageRuns = null }, 1);
        Check(Limits with { MaxAutoMicroBatches = null }, 1);
        Check(Limits with { MaxAutoMicroBatches = 1 }, 1);
        Check(Limits with { MaxAutoMicroBatches = 1025 }, 1);
        // A cap is not a request to consume every lease. With only two runs,
        // keeping one stage avoids duplicating the whole model for a small input.
        Check(Limits with { MaxStageRuns = 2 }, 1);
        Check(Limits with { MaxAutoMicroBatches = 2 }, 2);
        Check(Limits, 4, 4);
        Check(Limits, 1, stages: 2);
    }

    [Theory]
    [InlineData("mean")]
    [InlineData("fixed")]
    [InlineData("other-length")]
    [InlineData("axis")]
    public void InseparableOrIncompatibleResultsPreventAutomaticSlicing(string reason)
    {
        var m = Chain(3);
        var g = m.Graph;
        switch (reason)
        {
            case "mean":
                var reduce = Op("ReduceMean", ["x2"], "mean");
                reduce.Attribute.Add(new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 0 } });
                g.Node.Insert(2, reduce);
                g.Node.Insert(3, Op("Add", ["x2", "mean"], "shifted"));
                g.Node[^1].Input[0] = "shifted";
                break;
            case "fixed":
                g.Input[0].Type.TensorType.Shape.Dim[0].DimValue = 12;
                break;
            case "other-length":
                g.Initializer.Add(new TensorProto { Name = "fixed", DataType = 1, Dims = { 3 }, FloatData = { 1, 2, 3 } });
                g.Output.Add(Tensor("fixed", 1, 3));
                break;
            case "axis":
                g.Node.Add(Op("Transpose", ["x3"], "other"));
                g.Output.Add(Tensor("other", 1, 64, "batch"));
                break;
        }
        var feeds = new[] { Input("x0", new float[64 * 12], 12, 64) };
        var bytes = m.ToByteArray();
        var plan = Compiler.CompileSource(bytes, feeds, 0, null, 0, default, 1, Devices, Limits).ToArray();
        Assert.Equal(1, Assert.Single(plan).MicroBatchCount);
        Assert.Throws<NotSupportedException>(() => Compiler.CompileStages(bytes, feeds, 0, microBatchCount: 2).ToArray());
    }

    [Fact]
    public void AnOperatorThatDoesNotFitCanUseAutomaticBatchesOnlyWithinAllBounds()
    {
        var bytes = Chain(1).ToByteArray();
        var feeds = new[] { Input("x0", new float[64 * 12], 12, 64) };
        int target = bytes.Length + 3 * 4 * 64 * sizeof(float);
        CompiledOnnxStage[] Compile(OnnxCompilationDto? limit) =>
            Compiler.CompileSource(bytes, feeds, target, null, 0, default, 1, Devices, limit).ToArray();
        Assert.Throws<InvalidOperationException>(() => Compile(null));
        Assert.Throws<InvalidOperationException>(() => Compile(Limits with { MaxStageRuns = 2 }));
        Assert.Throws<InvalidOperationException>(() => Compile(Limits with { MaxAutoMicroBatches = 2 }));
        Assert.Equal(3, Assert.Single(Compile(Limits)).MicroBatchCount);
        Assert.Equal(3, Assert.Single(Compiler.CompileSource(bytes, feeds, target, null, 0,
            default, 1, [Devices[0]], Limits)).MicroBatchCount);
        var package = new OnnxPackageDto("test/weights", new string('b', 40), "model.onnx", bytes.Length, null, 1);
        Assert.Throws<InvalidOperationException>(() => Compile(Limits with { Package = package, MaxTransferBytes = bytes.Length }));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(33)]
    public void RepeatedPinnedReadsCanConstrainTheOnlyFittingBatchCount(int count)
    {
        const int channels = 128, bytes = channels * sizeof(float);
        int rows = count * 2 - 1;
        var m = Model();
        m.Graph.Input.Add(Tensor("x", 1, "batch", channels));
        m.Graph.Input.Add(Tensor("gain", 1));
        m.Graph.Initializer.Add(new TensorProto
        {
            Name = "offset", DataType = 1, Dims = { 1, channels }, DataLocation = TensorProto.Types.DataLocation.External,
            ExternalData = { new StringStringEntryProto { Key = "location", Value = "offset.bin" } }
        });
        m.Graph.Node.Add(Op("Add", ["x", "offset"], "shifted"));
        m.Graph.Node.Add(Op("Mul", ["shifted", "gain"], "y"));
        m.Graph.Output.Add(Tensor("y", 1, "batch", channels));
        var feeds = new[] { Input("x", new float[rows * channels], rows, channels), Input("gain", new[] { 0.125f }) };
        var source = m.ToByteArray();
        var package = new OnnxPackageDto("test/weights", new string('b', 40), "model.onnx", source.Length, null, bytes);
        var grant = new OnnxCompilationDto(1 << 20, 1, package, 1 << 20);
        var pinned = new Dictionary<string, long> { ["offset.bin"] = bytes };
        CompiledOnnxStage Plan(long target, int batches, OnnxCompilationDto limits) => Assert.Single(
            Compiler.CompileSource(source, feeds, target, null, 0, default, batches, Devices, limits, pinned,
                canReplicateInputs: true));
        var explicitPlan = Plan(0, count, grant);
        long peak = explicitPlan.EstimatedMemoryBytes;
        long cap = count * explicitPlan.MaterializedBytes;
        var adaptive = grant with { MaxAutoMicroBatches = 64, MaxStageRuns = 64, MaxTransferBytes = cap };
        Assert.Equal(count, Plan(peak, 1, adaptive).MicroBatchCount);
        Assert.Throws<InvalidOperationException>(() => Plan(peak, 1, adaptive with { MaxTransferBytes = cap - 1 }));
        Assert.Throws<InvalidOperationException>(() => Plan(peak - 1, 1, adaptive));
        // A v4 explicit count is authorized separately for each batch.
        Assert.Equal(count, Plan(peak, count, grant with { MaxTransferBytes = cap / count }).MicroBatchCount);
    }

    [BridgeParityTests.BridgeTheory]
    [InlineData("paired-onnx")]
    [InlineData("paired-transformers")]
    public void BertCanSelectALegalCombination(string source)
    {
        string directory = Path.Combine(Environment.GetEnvironmentVariable("INFINITEGPU_BRIDGE_FIXTURES")!, source);
        var bytes = File.ReadAllBytes(Path.Combine(directory, source == "paired-onnx" ? "model.onnx" : "inference/model.onnx"));
        var feeds = new[] { "input_ids", "attention_mask" }.Select(name =>
            NumpyTensor.Decode(name, File.ReadAllBytes(Path.Combine(directory, name + ".npy")))).ToArray();
        foreach (var target in new[] { 48 << 10, 42 << 20 })
        {
            var stages = Compiler.CompileSource(bytes, feeds, target, null, 0, default, 1, Devices, Limits).ToArray();
            int batches = stages[0].MicroBatchCount;
            Assert.Equal(2, batches);
            log.WriteLine($"Adaptive {source}, target {target}, {stages.Length} stages, {batches} batches.");
            Assert.All(stages, stage => Assert.Equal(batches, stage.MicroBatchCount));
            Assert.InRange(batches * stages.Length, 1, Limits.MaxStageRuns!.Value);
            if (target == 48 << 10) Assert.True(stages.Length >= 2);
            var results = Enumerable.Range(0, batches).SelectMany(index =>
                Inference.Compare(bytes, stages, InferenceTensors.Slice(feeds, index, batches).ToArray())["logits"]
                    .AsTensor<float>().ToArray()).ToArray();
            var expected = NumpyTensor.Decode("logits", File.ReadAllBytes(Path.Combine(directory, "expected", "logits.npy")))
                .AsTensor<float>().ToArray();
            Assert.Equal(expected.Length, results.Length);
            for (int i = 0; i < expected.Length; i++) Assert.InRange(Math.Abs(expected[i] - results[i]), 0, 1e-5);
        }
    }
}
