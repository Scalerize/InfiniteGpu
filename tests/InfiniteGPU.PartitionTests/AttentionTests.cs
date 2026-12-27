using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.AttentionFixture;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class AttentionTests
{
    internal static readonly StageCapacityDto[] Devices = Enumerable.Range(1, 4)
        .Select(rank => new StageCapacityDto(rank * (128L << 20), 2L << 30)).ToArray();

    [Theory]
    [InlineData(QkvLayout.Split, false, 2)]
    [InlineData(QkvLayout.Split, false, 3)]
    [InlineData(QkvLayout.Split, true, 4)]
    [InlineData(QkvLayout.Index, false, 3)]
    [InlineData(QkvLayout.Index, true, 4)]
    [InlineData(QkvLayout.TransposeThenIndex, false, 2)]
    [InlineData(QkvLayout.TransposeThenIndex, true, 3)]
    [InlineData(QkvLayout.Separate, false, 2)]
    [InlineData(QkvLayout.Separate, false, 3)]
    public void SeparateHeadsKeepWholeRowsAndNeverSplitTheSoftmaxAxis(QkvLayout layout, bool dynamicBias, int ranks)
    {
        var fixture = Create(layout, dynamicBias);
        var original = fixture.Program.ToByteArray();
        const int batches = 3;
        var plan = Compiler.CompileSource(original, fixture.Inputs, 0, null, ranks, default, batches,
            Devices, null, tensorParallel: true, canReplicateInputs: true).ToArray();
        var branches = AssertHeads(plan, ranks);
        var models = branches.Select(stage => ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph).ToArray();
        if (layout != QkvLayout.Separate)
        {
            // The input projection stores three blocks of five heads. No rank gets the
            // original matrix, and no column or bias element has to be loaded twice.
            Assert.DoesNotContain(plan.SelectMany(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Node),
                n => n.OpType is "Split" or "Gather");
            var weights = models.SelectMany(m => m.Initializer).Where(t => t.DataType == 1 && t.Dims.Count == 2).ToArray();
            Assert.Equal(3 * ranks, weights.Length);
            Assert.All(weights, t => Assert.InRange(t.Dims[0], Size, Width - Size));
            Assert.Equal(3L * Width * Width, weights.Sum(t => t.Dims[0] * t.Dims[1]));
            Assert.Equal(dynamicBias ? 0L : 3L * Width,
                models.SelectMany(m => m.Initializer).Where(t => t.DataType == 1 && t.Dims.Count == 1).Sum(t => t.Dims[0]));
        }
        else
        {
            Assert.All(branches, stage => Assert.DoesNotContain(stage.InputNames, n => n is "query" or "key" or "value"));
            var prefix = ModelProto.Parser.ParseFrom(plan[0].ModelBytes).Graph;
            Assert.Equal(4 * ranks, prefix.Node.Count(node => node.OpType == "Slice"));
        }
        var values = new List<float>();
        for (int i = 0; i < batches; i++)
        {
            var feeds = InferenceTensors.Slice(fixture.Inputs, i, batches, plan[0].SliceInputNames).ToArray();
            Assert.Same(fixture.Inputs[0], feeds[0]);
            values.AddRange(Inference.Compare(original, plan, feeds)["context"].AsTensor<float>());
        }
        var expected = Inference.Run(original, fixture.Inputs)["context"].AsTensor<float>();
        Assert.Equal(expected.Length, values.Count);
        for (int i = 0; i < values.Count; i++)
            Assert.InRange(Math.Abs(expected.GetValue(i) - values[i]), 0, 1e-5f);
    }

    [Theory]
    [InlineData("normalized-heads")]
    [InlineData("exposed")]
    [InlineData("reused")]
    public void SharedOrCoupledScoresRemainInASingleStage(string reason)
    {
        var fixture = Create(QkvLayout.Split);
        var graph = fixture.Program.Graph;
        if (reason == "normalized-heads") graph.Node.Single(n => n.OpType == "Softmax").Attribute[0].I = 1;
        if (reason == "exposed") graph.Output.Add(Tensor("probabilities", 1, "batch", Heads, Tokens, Tokens));
        if (reason == "reused")
        {
            graph.Node.Add(Op("Mul", ["scores", "probabilities"], "extra"));
            graph.Output.Add(Tensor("extra", 1, "batch", Heads, Tokens, Tokens));
        }
        var model = fixture.Program.ToByteArray();
        var plan = Compiler.CompileSource(model, fixture.Inputs, 0, null, 2, default, 1, Devices, null,
            tensorParallel: true).ToArray();
        Assert.Single(plan.SelectMany(stage => ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph.Node),
            node => node.OpType == "Softmax");
        Inference.Compare(model, plan, fixture.Inputs);
    }

    internal static CompiledOnnxStage[] AssertHeads(CompiledOnnxStage[] plan, int ranks)
    {
        var branches = plan.Where(stage =>
            ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph.Node.Any(n => n.OpType == "Softmax")).ToArray();
        Assert.Equal(ranks, branches.Length);
        Assert.All(branches, stage =>
        {
            var graph = ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph;
            Assert.Single(graph.Node, n => n.OpType == "Softmax");
            Assert.True(graph.Node.Count(n => n.OpType == "MatMul") >= 2);
            Assert.DoesNotContain(stage.PredecessorIndices, id => branches.Any(other => other.Index == id));
        });
        Assert.Contains(plan, stage => branches.All(branch => stage.PredecessorIndices.Contains(branch.Index)));
        return branches;
    }
}
