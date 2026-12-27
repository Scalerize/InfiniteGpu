using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class DenseSequenceTests
{
    private static void InlineIndices(GraphProto graph)
    {
        foreach (var t in graph.Initializer.Where(t => t.Name is "width" or "zero" or "end").ToArray())
        {
            graph.Initializer.Remove(t);
            var constant = Op("Constant", [], t.Name);
            constant.Attribute.Add(new AttributeProto
            {
                Type = AttributeProto.Types.AttributeType.Tensor, Name = "value", T = t
            });
            graph.Node.Insert(0, constant);
            if (graph.Output.All(o => o.Name != t.Name))
                graph.ValueInfo.Add(Tensor(t.Name, t.DataType, t.Dims.Cast<object>().ToArray()));
        }
    }

    private static string[] ConstantNames(GraphProto graph) =>
        graph.Node.Where(n => n.OpType == "Constant").Select(n => n.Output.Single()).Order().ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacedIndicesLoseOnlyTheirOwnUnusedConstants(bool preserve)
    {
        var model = Sequence(true);
        var graph = model.Graph;
        if (preserve)
        {
            graph.Output.Add(Tensor("zero", 7));
            graph.Node.Add(Op("Identity", ["end"], "returned"));
            graph.Output.Add(Tensor("returned", 7));
        }
        InlineIndices(graph);
        var data = new[] { Input("data", new[] { 1f, 2f, 3f, 4f, 5f }, 1, 5) };
        var admission = new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1 << 16, default);
        admission.Verify(data, default);
        var executable = ModelProto.Parser.ParseFrom(admission.Executable).Graph;
        Assert.Equal(preserve ? new[] { "end", "zero" } : [], ConstantNames(executable));
        Assert.Equal(preserve ? new[] { "end" } : [], executable.ValueInfo.Select(v => v.Name));
        var result = Inference.Run(admission.Executable, data);
        Assert.Equal(new[] { 4f, 5f, 1f, 2f, 3f }, result["answer"].AsTensor<float>().ToArray());
        if (!preserve) return;
        Assert.Equal(0L, result["zero"].AsTensor<long>().Single());
        Assert.Equal(-1L, result["returned"].AsTensor<long>().Single());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SiblingsProtectTheirOwnLexicalReads(bool choose)
    {
        var model = LexicalBranch();
        var graph = model.Graph;
        graph.Initializer.Remove(graph.Initializer.Single(i => i.Name == "__ig_lengths_0"));
        var condition = graph.Node[0];
        condition.Output.Add("selected");
        graph.Output.Add(Tensor("selected", 7));
        foreach (var branch in condition.Attribute)
        {
            string index = branch.Name == "then_branch" ? "end" : "zero";
            branch.G.Node.Add(Op("Identity", [index], "read"));
            branch.G.Output.Add(Tensor("read", 7));
        }
        InlineIndices(graph);
        var data = new[] { Input("data", new[] { 1f, 2f, 3f, 4f, 5f }, 1, 5), Input("choose", new[] { choose }) };
        var admission = new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1 << 16, default);
        admission.Verify(data, default);
        var executable = ModelProto.Parser.ParseFrom(admission.Executable).Graph;
        Assert.Equal(["end", "zero"], ConstantNames(executable));
        Assert.Equal(["end", "zero"], executable.ValueInfo.Select(v => v.Name).Order());
        var result = Inference.Run(admission.Executable, data);
        Assert.Equal(choose ? -1L : 0L, result["selected"].AsTensor<long>().Single());
    }

    [Fact]
    public void LoopDropsReplacedParentConstantsAndPreservesCarriedState()
    {
        var model = Sequence(true);
        var graph = model.Graph;
        graph.Node[0].Input[0] = "state";
        var body = new GraphProto
        {
            Name = "turn",
            Input = { Tensor("i", 7), Tensor("condition", 9), Tensor("state", 1, 1, 5) },
            Output = { Tensor("keep", 9), Tensor("answer", 1, 1, 5) },
            Node = { Op("Identity", ["condition"], "keep") }
        };
        body.Node.Add(graph.Node);
        var loop = Op("Loop", ["count", "", "data"], "result");
        loop.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Graph, Name = "body", G = body });
        graph.Node.Clear();
        graph.Node.Add(loop);
        graph.Output[0] = Tensor("result", 1, 1, 5);
        graph.Initializer.Add(new TensorProto { Name = "count", DataType = 7, Int64Data = { 2 } });
        InlineIndices(graph);
        var data = new[] { Input("data", new[] { 1f, 2f, 3f, 4f, 5f }, 1, 5) };
        var source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, 1 << 20, 1 << 16, default);
        admission.Verify(data, default);
        var executable = ModelProto.Parser.ParseFrom(admission.Executable).Graph;
        Assert.Empty(ConstantNames(executable));
        Assert.Empty(executable.ValueInfo);
        var result = Inference.Run(admission.Executable, data)["result"].AsTensor<float>().ToArray();
        Assert.Equal(new float[] { 2, 3, 4, 5, 1 }, result);
        Assert.Equal(Inference.Run(source, data)["result"].AsTensor<float>().ToArray(), result);
    }

    [Fact]
    public void ConstantWithSecondPayloadCannotBecomeAnIndex()
    {
        var model = Sequence(true);
        InlineIndices(model.Graph);
        var zero = model.Graph.Node.Single(n => n.Output[0] == "zero");
        zero.Attribute.Single().I = 0;
        var before = model.ToByteArray();
        Assert.False(DenseSequences.Lower(model, default));
        Assert.Equal(before, model.ToByteArray());
    }

    [Fact]
    public void UnrelatedConstantsRemainAndMalformedHelpersAreNotHidden()
    {
        var model = Sequence(true);
        InlineIndices(model.Graph);
        var zero = model.Graph.Node.Single(n => n.Output[0] == "zero");
        var other = zero.Clone();
        other.Output[0] = "untouched";
        model.Graph.Node.Add(other);
        model.Graph.Node.Add(zero.Clone());
        Assert.True(DenseSequences.Lower(model, default));
        Assert.Equal(["untouched", "zero", "zero"], ConstantNames(model.Graph));
        Assert.Equal(["zero"], model.Graph.ValueInfo.Select(v => v.Name));
    }
}
