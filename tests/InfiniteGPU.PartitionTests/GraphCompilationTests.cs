using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class GraphCompilationTests
{
    [Fact]
    public void ResidualSkipsStageAndOutputsRemainInRequestedOrder()
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("input", 1, "batch", 4));
        g.Input.Add(Tensor("scale", 1, "batch", 4));
        g.Node.Add(Op("Relu", ["input"], "residual"));
        g.Node.Add(Op("Neg", ["residual"], "hidden"));
        g.Node.Add(Op("Mul", ["hidden", "scale"], "gated"));
        g.Node.Add(Op("Add", ["residual", "gated"], "output"));
        g.Output.Add(Tensor("output", 1, "batch", 4));
        g.Output.Add(Tensor("hidden", 1, "batch", 4));
        NamedOnnxValue[] feeds =
        [
            Input("input", new float[] { 1, -2, 3, 5 }, 1, 4),
            Input("scale", new float[] { -1, 3, 2, 10 }, 1, 4)
        ];
        byte[] source = model.ToByteArray();
        var stages = Compiler.Compile(source, feeds, 1024, 4);
        Assert.Equal(4, stages.Count);
        Assert.Equal([0, 1, 2], stages[3].PredecessorIndices);
        Assert.Equal(["output", "hidden"], stages[3].FinalOutputNames);
        Assert.Contains("scale", stages[2].InputNames);
        Assert.Equal(3L * 16, stages[3].TransferBytes);
        Assert.Equal(4, stages.Sum(s => Parser.Deserialize(s.ModelBytes).Graph.Node.Count));
        Inference.Compare(source, stages, feeds);
        // No exemplar dimensions baked into a reused dynamic boundary.
        Inference.Compare(source, stages,
            [Input("input", new float[8], 2, 4), Input("scale", new float[8], 2, 4)]);
    }

    [Fact]
    public void IndependentBranchesHaveNoFalseDependency()
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, 4));
        g.Node.Add(Op("Relu", ["x"], "r"));
        g.Node.Add(Op("Abs", ["x"], "a"));
        g.Node.Add(Op("Sub", ["r", "a"], "y"));
        g.Output.Add(Tensor("y", 1, 4));
        NamedOnnxValue[] inputs = [Input("x", new float[] { 1, -2, 3, -4 }, 4)];
        var plan = Partitioner.PartitionModel(model, inputs, 4096, 3);
        Assert.Equal(2, plan.RootNodes.Count);
        Assert.Equal(2, plan.MaxParallelism);
        Assert.Equal(2, plan.ExecutionLevels.Count);
        Assert.Single(plan.LeafNodes);
        Assert.Empty(plan.Nodes[1].PreviousNodes);
        Assert.Equal(2, plan.Nodes[2].PreviousNodes.Count);
        var bytes = model.ToByteArray();
        var compiled = Compiler.Compile(bytes, inputs, 4096, 3);
        for (int i = 0; i < plan.Nodes.Count; ++i)
            Assert.Equal(compiled[i].ModelBytes, Parser.Serialize(Parser.CreateSubModel(model, plan.Nodes[i])));
        Inference.Compare(bytes, compiled, inputs);
    }

    [Fact]
    public void IntegerInputsScalarAndReusedFanInRetainTheirTypes()
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("ids", 7, "batch", 2));
        g.Input.Add(Tensor("bias", 7));
        g.Node.Add(Op("Add", ["ids", "bias"], "next"));
        g.Node.Add(Op("Add", ["next", "next"], "sum"));
        g.Node.Add(Op("Greater", ["sum", "ids"], "accepted"));
        g.Output.Add(Tensor("accepted", 9, "batch", 2));
        NamedOnnxValue[] inputs = [Input("ids", new long[] { 9, -100, 4, 7 }, 2, 2), Input("bias", new long[] { 3 })];
        var bytes = model.ToByteArray();
        var stages = Compiler.Compile(bytes, inputs, 1024, 3);
        Assert.Equal(32, stages[1].TransferBytes);
        Assert.Single(stages[1].InputNames);
        Assert.Equal(7, Parser.Deserialize(stages[0].ModelBytes).Graph.Output[0].Type.TensorType.ElemType);
        Inference.Compare(bytes, stages, inputs);
    }

    [Fact]
    public void TwoOutputsFromOneOperatorCrossAStageBoundary()
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("data", 1, "batch", 4));
        var split = Op("Split", ["data"], "left", "right");
        split.Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
        g.Node.Add(split);
        g.Node.Add(Op("Sub", ["left", "right"], "diff"));
        g.Output.Add(Tensor("diff", 1, "batch", 2));
        NamedOnnxValue[] inputs = [Input("data", new float[] { 1, -2, 4, 8 }, 1, 4)];
        byte[] bytes = model.ToByteArray();
        var stages = Compiler.Compile(bytes, inputs, 1024, 2);
        Assert.Equal(["left", "right"], stages[0].OutputNames);
        Assert.Equal([0], stages[1].PredecessorIndices);
        Inference.Compare(bytes, stages, inputs);
    }

    [Fact]
    public void ConstantsAreKeptCloseToTheirFirstConsumer()
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, 2, 2));
        g.Initializer.Add(new TensorProto { Name = "w", Dims = { 2, 2 }, DataType = 1, FloatData = { 3, -1, 5, 2 } });
        g.Node.Add(Op("Transpose", ["w"], "transposed"));
        g.Node.Add(Op("Relu", ["x"], "activation"));
        g.Node.Add(Op("MatMul", ["activation", "transposed"], "y"));
        g.Output.Add(Tensor("y", 1, 2, 2));
        NamedOnnxValue[] inputs = [Input("x", new float[] { 1, -2, 3, 4 }, 2, 2)];
        byte[] bytes = model.ToByteArray();
        var stages = Compiler.Compile(bytes, inputs, 4096, 2);
        Assert.Empty(Parser.Deserialize(stages[0].ModelBytes).Graph.Initializer);
        Assert.Equal(["activation"], stages[0].OutputNames);
        Assert.Equal(["Transpose", "MatMul"], Parser.Deserialize(stages[1].ModelBytes).Graph.Node.Select(n => n.OpType));
        Inference.Compare(bytes, stages, inputs);
    }

    [Fact]
    public void ConvolutionAndPoolingInferRealSpatialShapes()
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("image", 1, "batch", 1, 5, 5));
        g.Initializer.Add(new TensorProto { Name = "k", Dims = { 2, 1, 3, 3 }, DataType = 1,
            FloatData = { Enumerable.Range(1, 18).Select(x => x / 100f) } });
        g.Node.Add(Op("Conv", ["image", "k"], "conv"));
        g.Node.Add(Op("Relu", ["conv"], "pos"));
        g.Node.Add(Op("GlobalAveragePool", ["pos"], "out"));
        g.Output.Add(Tensor("out", 1, "batch", 2, 1, 1));
        NamedOnnxValue[] inputs = [Input("image", Enumerable.Range(1, 50).Select(x => (float)x).ToArray(), 2, 1, 5, 5)];
        byte[] bytes = model.ToByteArray();
        var stages = Compiler.Compile(bytes, inputs, 4096, 3);
        Assert.Equal(2 * 2 * 3 * 3 * sizeof(float), stages[1].TransferBytes);
        Inference.Compare(bytes, stages, inputs);
    }
}
