using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class ConditionalTests
{
    [Fact]
    public void AtomicNestedBranchesCarryImplicitInputsAndWeightsAcrossCuts()
    {
        var source = Conditional().ToByteArray();
        var stages = Compiler.Compile(source, Feeds(true, false), 8192, 3);
        Assert.Equal(3, stages.Count);
        Assert.Equal(["choose", "nested", "residual"], stages[1].InputNames);
        Assert.Equal([0], stages[1].PredecessorIndices);
        var conditional = Parser.Deserialize(stages[1].ModelBytes).Graph;
        Assert.Equal("If", conditional.Node.Single().OpType);
        Assert.Equal("delta", conditional.Initializer.Single().Name);
        Assert.Empty(Parser.Deserialize(stages[0].ModelBytes).Graph.Initializer);
        foreach (bool outer in new[] { false, true })
            foreach (bool inner in new[] { false, true })
                Inference.Compare(source, stages, Feeds(outer, inner));
    }

    [Fact]
    public void MissingCaptureUnknownOutputAndIncompatibleBranchAreRejectedBeforeExecution()
    {
        var graph = Conditional();
        var elseBody = graph.Graph.Node[1].Attribute[1].G;
        elseBody.Node[0].Input[0] = "unknown";
        Assert.Throws<InvalidOperationException>(() => Compiler.Compile(graph.ToByteArray(), Feeds(true, true), 8192));
        elseBody.Node[0].Input[0] = "residual";
        elseBody.Output[0].Name = "unknown";
        Assert.Throws<InvalidOperationException>(() => Compiler.Compile(graph.ToByteArray(), Feeds(true, true), 8192));
        elseBody.Output[0] = Tensor("otherwise", 1, 1);
        elseBody.Node[0] = Op("Identity", ["delta"], "otherwise");
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(graph.ToByteArray(), Feeds(true, true), 8192));
    }

    [Fact]
    public void WorkerRechecksAChangedPredicateEvenIfTheFeedShapesAreIdentical()
    {
        var model = Conditional();
        // This declaration only describes a singleton input and is invalid on the active path.
        var body = model.Graph.Node[1].Attribute[1].G;
        body.Output[0] = Tensor("otherwise", 1, 1, 4);
        var source = model.ToByteArray();
        var worker = new ExecutionAdmission(source, 1L << 22, 1 << 20, default);
        var data = Feeds(true, false);
        data[0] = Input("x", new float[12], 3, 4);
        worker.Verify(data, default);
        data[1] = Input("choose", new[] { false });
        Assert.Throws<ArgumentException>(() => worker.Verify(data, default));
    }

    private static NamedOnnxValue[] Feeds(bool choose, bool nested) =>
    [
        Input("x", new float[] { 1, -3, 5, 0 }, 1, 4),
        Input("choose", new bool[] { choose }),
        Input("nested", new bool[] { nested })
    ];

    private static ModelProto Conditional(string axis = "batch")
    {
        var model = Model("nested");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, axis, 4));
        graph.Input.Add(Tensor("choose", 9));
        graph.Input.Add(Tensor("nested", 9));
        graph.Initializer.Add(new TensorProto { Name = "delta", Dims = { 1 }, FloatData = { 2 }, DataType = 1 });
        graph.Node.Add(Op("Relu", ["x"], "residual"));
        var gate = Op("If", ["choose"], "value");
        var nested = Op("If", ["nested"], "inner");
        nested.Attribute.Add(Branch("then_branch", Op("Add", ["residual", "delta"], "positive")));
        nested.Attribute.Add(Branch("else_branch", Op("Mul", ["residual", "delta"], "doubled")));
        gate.Attribute.Add(Branch("then_branch", nested));
        gate.Attribute.Add(Branch("else_branch", Op("Sub", ["residual", "delta"], "otherwise")));
        graph.Node.Add(gate);
        graph.Node.Add(Op("Neg", ["value"], "output"));
        graph.Output.Add(Tensor("output", 1, axis, 4));
        return model;

        AttributeProto Branch(string name, NodeProto node) => new()
        {
            Name = name,
            Type = AttributeProto.Types.AttributeType.Graph,
            G = new GraphProto
            {
                Name = node.Output[0], Node = { node }, Output = { Tensor(node.Output[0], 1, axis, 4) }
            }
        };
    }
}
