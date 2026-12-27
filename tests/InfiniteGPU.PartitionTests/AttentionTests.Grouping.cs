using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.AttentionFixture;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class AttentionTests
{
    [Theory]
    [InlineData(QkvLayout.Split)]
    [InlineData(QkvLayout.TransposeThenIndex)]
    public void PreserveTheSideAndOrderOfScalesAppliedBeforeTheScore(QkvLayout layout)
    {
        var fixture = Create(layout, dynamicBias: true);
        var graph = fixture.Program.Graph;
        graph.Initializer.Add(new TensorProto { Name = "factor", DataType = 1, Dims = { Heads, 1, 1 },
            FloatData = { .5f, 1f, 1.5f, 2f, 2.5f } });
        var score = graph.Node.Single(n => n.Output[0] == "scores");
        int index = graph.Node.IndexOf(score);
        graph.Node.Insert(index++, Op("Identity", ["query"], "q"));
        graph.Node.Insert(index++, Op("Div", ["q", "factor"], "q_scaled"));
        graph.Node.Insert(index, Op("Sub", ["offset", "key"], "k_offset"));
        score.Input[0] = "q_scaled";
        score.Input[1] = "k_offset";
        var source = fixture.Program.ToByteArray();
        var plan = Compiler.CompileSource(source, fixture.Inputs, 0, null, 3, default, 3,
            Devices, null, tensorParallel: true, canReplicateInputs: true).ToArray();
        var ranks = AssertHeads(plan, 3);
        Assert.All(ranks, stage =>
        {
            var nodes = ModelProto.Parser.ParseFrom(stage.ModelBytes).Graph.Node;
            Assert.Equal(5, nodes.Count(n => n.OpType == "MatMul"));
            Assert.Single(nodes, n => n.OpType == "Div");
            Assert.Single(nodes, n => n.OpType == "Sub");
        });
        for (int batch = 0; batch < 3; batch++)
            Inference.Compare(source, plan, InferenceTensors.Slice(fixture.Inputs, batch, 3, plan[0].SliceInputNames).ToArray());
    }

    [Theory]
    [InlineData("repeated")]
    [InlineData("dimension")]
    [InlineData("published")]
    public void AmbiguousPackedDimensionsKeepTheOriginalSelection(string reason)
    {
        var fixture = Create(QkvLayout.TransposeThenIndex);
        var graph = fixture.Program.Graph;
        if (reason == "repeated")
            graph.Initializer.Single(t => t.Name == "value_index").Int64Data[0] = 0;
        if (reason == "dimension")
        {
            // D and the number of QKV blocks are both 3. Swapping them preserves
            // all tensor shapes but would silently permute the projection weights.
            var perm = graph.Node.Single(n => n.Output[0] == "blocks").Attribute[0].Ints;
            perm[0] = 4;
            perm[4] = 2;
        }
        if (reason == "published")
            graph.Output.Add(Tensor("blocks", 1, 3, "batch", Heads, Tokens, Size));
        var model = fixture.Program.ToByteArray();
        var plan = Compiler.CompileSource(model, fixture.Inputs, 0, null, 2, default, 1,
            Devices, null, tensorParallel: true).ToArray();
        AssertHeads(plan, 2);
        Assert.Equal(3, plan.SelectMany(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Node)
            .Count(node => node.OpType == "Gather"));
        Inference.Compare(model, plan, fixture.Inputs);
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(1, 11)]
    [InlineData(Heads, 9)]
    public void DifferentSequenceLengthsAndSharedKeysKeepStaticHeadBiasLocal(int kvHeads, int sourceTokens)
    {
        var fixture = Create(QkvLayout.Separate, sourceTokens: sourceTokens, kvHeads: kvHeads);
        var graph = fixture.Program.Graph;
        var constant = Op("Constant", [], "offset");
        var data = new TensorProto { DataType = 1, Dims = { Heads, 1, sourceTokens } };
        data.FloatData.Add(fixture.Inputs[0].AsTensor<float>());
        constant.Attribute.Add(new AttributeProto { Name = "value", Type = AttributeProto.Types.AttributeType.Tensor, T = data });
        graph.Input.RemoveAt(0);
        graph.Node.Insert(0, constant);
        var inputs = fixture.Inputs[1..];
        var model = fixture.Program.ToByteArray();
        var plan = Compiler.CompileSource(model, inputs, 0, null, 3, default, 3,
            Devices, null, tensorParallel: true, canReplicateInputs: true).ToArray();
        var branches = AssertHeads(plan, 3);
        var biases = branches.Select(s => Assert.Single(ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Initializer,
            t => t.DataType == 1 && t.Dims.Count == 3)).ToArray();
        Assert.Equal(Heads, biases.Sum(t => t.Dims[0]));
        Assert.All(branches, stage =>
        {
            Assert.Equal(kvHeads == 1, stage.InputNames.Contains("key"));
            Assert.Equal(kvHeads == 1, stage.InputNames.Contains("value"));
        });
        for (int batch = 0; batch < 3; batch++)
            Inference.Compare(model, plan, InferenceTensors.Slice(inputs, batch, 3, plan[0].SliceInputNames).ToArray());
    }
}
