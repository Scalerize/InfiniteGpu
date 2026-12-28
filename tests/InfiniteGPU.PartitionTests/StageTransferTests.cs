using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class StageTransferTests
{
    private const long Capacity = 12L << 30;

    [Fact]
    public void TwoGiBIntermediateMustStayOnOneComputerEvenWhenRamFits()
    {
        // Only shape information is needed. No allocation proportional to this activation.
        var model = Expansion(1 << 29);
        var graph = Analyze(model);
        Assert.Equal(2L << 30, graph["wide"].Bytes);
        var budget = new StageBudget(Capacity);
        var window = new StageWindow(graph, budget.Limits);
        window.Measure(0, 1);
        Assert.True(window.Required < Capacity);
        Assert.False(window.FitsTransfer());

        Assert.Single(Compile(model, 1));
        RefusesBeforeUpload(model, 2);
        model.Graph.Output.Clear();
        model.Graph.Node.Add(Op("Relu", ["result"], "end"));
        model.Graph.Output.Add(Tensor("end", 1, 1));
        var split = Compile(model, 2).ToArray();
        Assert.Equal(2, split.Length);
        Assert.Equal(["result"], split[0].OutputNames);
        Assert.Equal(["result"], split[1].InputNames);
    }

    [Fact]
    public void HeaderBelongsToOneArtifactAndTheExactBoundaryFits()
    {
        var model = Expansion(16_384);
        int size = 16_384 * sizeof(float) + TensorCodec.HeaderBytes(1);
        Assert.Equal(2, Compile(model, 2, new(size, size)).Count());
        RefusesBeforeUpload(model, 2, new(size - 1, size));
        Assert.Equal(2, Compile(model, 2, new(size, 4096)).Count());

        var graph = Analyze(model);
        var window = new StageWindow(graph, new(4, size));
        window.Measure(0, graph.Nodes.Length);
        Assert.True(window.FitsTransfer());
        Assert.False(window.FitsTransfer(repeat: true));
    }

    [Fact]
    public void RawOutputVolumeAndOneArtifactAreSeparateQuotas()
    {
        var model = Expansion(128);
        var g = model.Graph;
        g.Node.RemoveAt(1);
        g.Node.Add(Op("Split", ["wide"], "a", "b"));
        g.Node.Add(Op("Add", ["a", "b"], "result"));
        g.Output[0] = Tensor("result", 1, 64);
        var window = new StageWindow(Analyze(model), new(511, 4096));
        window.Measure(0, 2);
        Assert.Equal(2, window.Outgoing);
        Assert.Equal(512, window.OutputBytes);
        Assert.False(window.FitsTransfer());
        RefusesBeforeUpload(model, 2, new(511, 4096));
        // Two headers are charged to two files. Exactly 512 raw bytes fit in aggregate.
        var parts = Compile(model, 2, new(512, 4096)).ToArray();
        Assert.Equal(["a", "b"], parts[0].OutputNames);
        Assert.Equal(["a", "b"], parts[1].InputNames);
    }

    [Fact]
    public void SuffixIncludesOriginalFeedsAndCanRecoverByIncludingTheProducer()
    {
        var model = Expansion(64);
        var g = model.Graph;
        g.Input.Add(Tensor("bias", 1, 64));
        g.Node.Insert(1, Op("Add", ["wide", "bias"], "biased"));
        g.Node[2].Input[0] = "biased";
        var graph = Analyze(model);
        var limits = new StageLimits(300, 4096);
        var suffix = new StageWindow(graph, limits);
        suffix.StartSuffix();
        suffix.Prepend();
        Assert.True(suffix.FitsTransfer());
        suffix.Prepend();
        Assert.Equal(512, suffix.FeedBytes);
        Assert.False(suffix.FitsTransfer());
        suffix.Prepend();
        Assert.Equal(260, suffix.FeedBytes);
        Assert.True(suffix.FitsTransfer());
        var parts = Compile(model, 2, limits, extra: [Input("bias", new float[64], 64)]).ToArray();
        Assert.Equal(["biased"], parts[0].OutputNames);
        Assert.Equal(["biased"], parts[1].InputNames);
    }

    [Theory]
    [InlineData(512)]
    [InlineData(StagePorts.MaximumCount)]
    [InlineData(StagePorts.MaximumCount + 1)]
    public void ManyPrivateValuesCanStayTogetherWhenTooNumerousToSend(int count)
    {
        string[] names = Enumerable.Range(0, count).Select(i => $"part{i}").ToArray();
        var model = Fanout(names);
        var g = model.Graph;
        var graph = Analyze(model);
        var budget = new StageBudget(Capacity);
        var window = new StageWindow(graph, budget.Limits);
        window.Measure(0, 1);
        Assert.Equal(count, window.Outgoing);
        Assert.Equal(count == 512, window.FitsTransfer());
        window.Measure(1, 2);
        Assert.Equal(count, window.Incoming);
        Assert.Equal(count <= StagePorts.MaximumCount, window.FitsTransfer());
        Assert.Equal(count == 512,
            new StagePlanner(graph, budget, 2, default).TryPlan(model.CalculateSize()) != null);
        g.Output.Clear();
        g.Node.Add(Op("Relu", ["merged"], "end"));
        g.Output.Add(Tensor("end", 1, count));
        var plan = new StagePlanner(Analyze(model), budget, 2, default).Plan(model.CalculateSize());
        if (count > 512) Assert.Equal(["merged"], plan.Nodes[0].OutputNames);
    }

    [Fact]
    public void OneExtraReceiptByteMakesARealBoundaryInadmissible()
    {
        var names = Enumerable.Range(0, 512).Select(i => $"p{i:D3}").ToArray();
        names[^1] += "aaaaaaa";
        int remaining = TensorFileResult.OutputBudget - names.Sum(TensorFileResult.ActivationBytes);
        for (int i = 0; i < names.Length - 1 && remaining > 0; i++)
        {
            int extend = Math.Min(500, remaining / 2);
            names[i] += new string('a', extend);
            remaining -= 2 * extend;
        }
        Assert.Equal(0, remaining);
        Assert.True(TensorFileResult.FitsActivations(names));
        Assert.True(CanSend());
        names[^1] = names[^1][..^7] + "名";
        Assert.Equal(TensorFileResult.OutputBudget + 1, names.Sum(TensorFileResult.ActivationBytes));
        Assert.False(TensorFileResult.FitsActivations(names));
        Assert.False(CanSend());

        bool CanSend() => new StagePlanner(Analyze(Fanout(names)), new StageBudget(Capacity), 2, default)
            .TryPlan(0) != null;
    }

    [Theory]
    [InlineData("block_1/output:scores 2")]
    [InlineData("préfixe+/😺名~&%")]
    [InlineData("v'<>#/[]@")]
    public void ReceiptEstimateMatchesRealSerialization(string name)
    {
        string uri = ArtifactReference.Create(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Output, name, "igt");
        var output = TensorFileResult.Create(name, uri, new string('f', 64), "Binary", "igt");
        var legacy = new { tensorName = name, fileUrl = uri, sha256 = new string('f', 64),
            payloadType = "Binary", format = "igt", fileFormat = "igt" };
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(legacy), JsonSerializer.SerializeToUtf8Bytes(output));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(output).Length + 1, TensorFileResult.ActivationBytes(name));
    }

    [Theory]
    [InlineData("a", 512, true)]
    [InlineData("a", 513, false)]
    [InlineData("名", 512, false)]
    [InlineData("i\u0001", 1, false)]
    public void InternalNamesDoNotHaveToFitOnTheWire(string symbol, int repetitions, bool transferable)
    {
        var name = string.Concat(Enumerable.Repeat(symbol, repetitions));
        var model = Model("private_names");
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, 1));
        g.Node.Add(Op("Relu", ["x"], name));
        g.Node.Add(Op("Relu", [name], "result"));
        g.Output.Add(Tensor("result", 1, 1));
        var graph = Analyze(model);
        var budget = new StageBudget(Capacity);
        Assert.Equal(transferable, new StagePlanner(graph, budget, 2, default).TryPlan(model.CalculateSize()) != null);
        Assert.Single(new StagePlanner(graph, budget, 1, default).Plan(model.CalculateSize()).Nodes);
    }

    [Fact]
    public void OriginalInputsAreNotCountedTwiceAndTheCompactPlanCanDropUnusedFeeds()
    {
        var model = Model("unused_feeds");
        var g = model.Graph;
        for (int i = 0; i < StagePorts.MaximumCount; ++i) g.Input.Add(Tensor($"input{i}", 1, 1));
        g.Node.Add(Op("Add", ["input0", "input0"], "y"));
        g.Output.Add(Tensor("y", 1, 1));
        var budget = new StageBudget(Capacity);
        Assert.True(new StagePlanner(Analyze(model), budget, 1, default).Plan(model.CalculateSize()).ReuseSource);
        g.Input.Add(Tensor("unused", 1, 1));
        var compact = new StagePlanner(Analyze(model), budget, 1, default).Plan(model.CalculateSize());
        Assert.False(compact.ReuseSource);
        Assert.Equal(["input0"], compact.Nodes[0].InputNames);
    }

    [Fact]
    public void AutomaticMicrobatchesRespectTheSameLimitsAsTheUnsplitProgram()
    {
        var contract = new OnnxCompilationDto(1 << 20, 2) { MaxAutoMicroBatches = 3, MaxStageRuns = 3 };
        var inputs = new[] { Input("x0", new float[7 * 64], 7, 64) };
        var data = Chain(1).ToByteArray();
        var limits = StageLimits.Resolve(256, 512, 3 * 64 * sizeof(float));
        var result = Compiler.CompileSource(data, inputs, Capacity, null, 0, default, 1, null,
            contract, limits: limits);
        Assert.Equal(3, Assert.Single(result).MicroBatchCount);
        var shortage = StageLimits.Resolve(256, 512, limits.TensorBytes - 1);
        using var rejected = Compiler.CompileSource(data, inputs, Capacity, null, 0, default, 1, null,
            contract, limits: shortage).GetEnumerator();
        Assert.Throws<InvalidOperationException>(() => rejected.MoveNext());
    }

    [Fact]
    public void ServerCanTightenButCannotRaiseLocalLimits()
    {
        var limits = StageLimits.Resolve(128, 32, 512 << 20);
        Assert.Equal(128 << 20, limits.TensorBytes);
        Assert.Equal(32 << 20, limits.ContributionBytes);
        var budget = new StageBudget(Capacity, compilation: new(1L << 30, 2)
        {
            MaxGradientContributionBytes = 512 << 20
        }, limits: limits);
        Assert.Equal(32L << 20, budget.WireCeiling);
        Assert.Equal(32 << 20, budget.MaxGradientContributionBytes);
        Assert.Equal(StageLimits.Default, StageLimits.Resolve(2047, 2047, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => StageLimits.Resolve(256, 256, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => StageLimits.Resolve(2048, 256, null));
    }

    private static ModelProto Fanout(string[] names)
    {
        var model = Model("fanout");
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, names.Length));
        g.Node.Add(Op("Split", ["x"], names));
        var merge = Op("Concat", names, "merged");
        merge.Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int, I = 0 });
        g.Node.Add(merge);
        g.Output.Add(Tensor("merged", 1, names.Length));
        return model;
    }

    private static ModelProto Expansion(int width)
    {
        var model = Model("expand");
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, 1));
        g.Initializer.Add(new TensorProto { Name = "dims", DataType = 7, Dims = { 1 }, Int64Data = { width } });
        g.Node.Add(Op("Expand", ["x", "dims"], "wide"));
        g.Node.Add(Op("ReduceMean", ["wide"], "result"));
        g.Output.Add(Tensor("result", 1, 1));
        return model;
    }

    private static OnnxGraph Analyze(ModelProto model) =>
        new(model, new Dictionary<string, TensorLayout>(), new OnnxWeights(null), default);

    private static IEnumerable<CompiledOnnxStage> Compile(ModelProto model, int stages,
        StageLimits? limits = null, NamedOnnxValue[]? extra = null) =>
        Compiler.CompileSource(model.ToByteArray(), [Input("x", new[] { 1f }, 1), .. extra ?? []], Capacity,
            null, stages, default, 1, null, null, limits: limits);

    private static void RefusesBeforeUpload(ModelProto model, int stages, StageLimits? limits = null)
    {
        using var iterator = Compile(model, stages, limits).GetEnumerator();
        Assert.Throws<InvalidOperationException>(() => iterator.MoveNext());
    }
}
