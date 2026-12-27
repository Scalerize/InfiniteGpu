using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class DenseSequenceTests
{
    private static ModelProto Sequence(bool vector)
    {
        var model = Model("packaging");
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, "batch", 5));
        graph.Output.Add(Tensor("answer", 1, "batch", 5));
        graph.Initializer.Add(vector
            ? new TensorProto { Name = "width", DataType = 7, Dims = { 2 }, Int64Data = { 3, 2 } }
            : new TensorProto { Name = "width", DataType = 7, Int64Data = { 3 } });
        graph.Initializer.Add(new TensorProto { Name = "zero", DataType = 7, Int64Data = { 0 } });
        graph.Initializer.Add(new TensorProto { Name = "end", DataType = 7, Int64Data = { -1 } });
        var split = Op("SplitToSequence", ["data", "width"], "seq");
        var join = Op("Concat", ["right", "left"], "answer");
        foreach (var node in new[] { split, join })
            node.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "axis", I = -1 });
        graph.Node.Add([split, Op("SequenceAt", ["seq", "end"], "right"), Op("SequenceAt", ["seq", "zero"], "left"), join]);
        return model;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StaticSequenceIsBudgetedAsDenseValues(bool vector)
    {
        var model = Sequence(vector).ToByteArray();
        var admission = new ExecutionAdmission(model, 1 << 20, 1 << 16, default);
        var graph = ModelProto.Parser.ParseFrom(admission.Executable).Graph;
        Assert.Equal(["Split", "Concat"], graph.Node.Select(n => n.OpType));
        var feeds = new[] { Input("data", new[] { 1f, 2f, 3f, 4f, 5f }, 1, 5) };
        admission.Verify(feeds, default);
        var stages = Compiler.Compile(model, feeds, 1 << 20, 2);
        var actual = Inference.Compare(model, stages, feeds);
        Assert.Equal(new[] { 4f, 5f, 1f, 2f, 3f }, actual["answer"].AsTensor<float>().ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PartialRepeatedAccessDoesNotChangeRankOrOrder(bool squeeze)
    {
        var model = Sequence(false);
        var graph = model.Graph;
        var split = graph.Node[0];
        if (squeeze)
        {
            split.Input.RemoveAt(1);
            split.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "keepdims", I = 0 });
        }
        graph.Node[1].Input[1] = "zero";
        graph.Output.Clear();
        graph.Output.Add(squeeze ? Tensor("answer", 1, 2) : Tensor("answer", 1, 1, 6));
        var bytes = model.ToByteArray();
        var admission = new ExecutionAdmission(bytes, 1 << 20, 1 << 16, default);
        var feeds = new[] { Input("data", new[] { 1f, 2f, 3f, 4f, 5f }, 1, 5) };
        admission.Verify(feeds, default);
        var stages = Compiler.Compile(bytes, feeds, 1 << 20, 2);
        var actual = Inference.Compare(bytes, stages, feeds);
        float[] expected = squeeze ? [1f, 1f] : [1f, 2f, 3f, 1f, 2f, 3f];
        Assert.Equal(expected, actual["answer"].AsTensor<float>().ToArray());
    }

    private static ModelProto LexicalBranch()
    {
        var model = Sequence(true);
        var graph = model.Graph;
        graph.Node.Clear();
        graph.Output.Clear();
        graph.Output.Add(Tensor("result", 1, "batch", 5));
        graph.Input.Add(Tensor("choose", 9));
        graph.Initializer.Add(new TensorProto { Name = "__ig_lengths_0", DataType = 7, Int64Data = { 1 } });
        var choice = Op("If", ["choose"], "chosen");
        foreach (var name in new[] { "then_branch", "else_branch" })
        {
            var body = Sequence(true).Graph;
            body.Name = name;
            body.Input.Clear();
            body.Initializer.Clear();
            if (name == "else_branch")
            {
                var concat = body.Node[3];
                concat.Input[0] = "left";
                concat.Input[1] = "right";
            }
            choice.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Graph, Name = name, G = body });
        }
        graph.Node.Add(choice);
        graph.Node.Add(Op("Identity", ["chosen"], "result"));
        return model;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BranchesCanUseOnlyCapturedImmutableIndices(bool value)
    {
        var model = LexicalBranch();
        var bytes = model.ToByteArray();
        var admission = new ExecutionAdmission(bytes, 1 << 20, 1 << 16, default);
        var graph = ModelProto.Parser.ParseFrom(admission.Executable).Graph;
        var branches = graph.Node[0].Attribute.Select(a => a.G).ToArray();
        Assert.All(branches, branch => Assert.Equal(["Split", "Concat"], branch.Node.Select(n => n.OpType)));
        var names = branches.SelectMany(b => b.Initializer).Select(i => i.Name).ToArray();
        Assert.Equal(2, names.Distinct().Count());
        Assert.DoesNotContain("__ig_lengths_0", names);
        var feeds = new[] { Input("data", new[] { 1f, 2f, 3f, 4f, 5f }, 1, 5), Input("choose", new[] { value }) };
        admission.Verify(feeds, default);
        var stages = Compiler.Compile(bytes, feeds, 1 << 20, 2);
        var result = Inference.Compare(bytes, stages, feeds);
        float[] expected = value ? [4, 5, 1, 2, 3] : [1, 2, 3, 4, 5];
        Assert.Equal(expected, result["result"].AsTensor<float>().ToArray());
    }

    [Fact]
    public void NeverUseTheDefaultOfAnOverridableCapturedInput()
    {
        var model = LexicalBranch();
        model.Graph.Input.Add(Tensor("end", 7));
        Assert.Throws<NotSupportedException>(() =>
            new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1 << 16, default));
    }

    [Theory]
    [InlineData("out-of-bounds")]
    [InlineData("nonconstant")]
    [InlineData("escape")]
    public void NonStaticSequencesAreNeverTreatedAsTensors(string error)
    {
        var model = Sequence(false);
        var graph = model.Graph;
        if (error == "out-of-bounds") graph.Initializer[2].Int64Data[0] = 2;
        if (error == "nonconstant") graph.Input.Add(Tensor("end", 7));
        if (error == "escape") graph.Node.Add(Op("SequenceLength", ["seq"], "leaked"));
        Assert.Throws<NotSupportedException>(() => new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1 << 16, default));
    }
}
