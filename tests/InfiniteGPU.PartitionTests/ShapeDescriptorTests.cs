using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class ShapeDescriptorTests
{
    [Theory]
    [InlineData(OperationKind.Reshape)]
    [InlineData(OperationKind.Expand)]
    [InlineData(OperationKind.Squeeze)]
    [InlineData(OperationKind.Unsqueeze)]
    public void ImmutableShapeIsCapturedWithoutDroppingTheNativeDependency(OperationKind operation)
    {
        var (model, parameter) = Create(operation);
        model.Graph.Initializer.Add(parameter);
        var original = model.ToByteArray();
        var inputs = TensorLayout.ReadInputs([Input("x", new float[] { 1, 2 }, 1, 2)]);
        var graph = new OnnxGraph(model, inputs, new(null), default);
        var node = Assert.Single(graph.Nodes);
        var descriptor = Assert.IsType<ShapeTransform>(node.Semantics);
        Assert.Equal(operation, descriptor.Kind);
        Assert.Equal(parameter.Int64Data.ToArray(), descriptor.Parameters.ToArray());
        Assert.Contains(graph["shape"], node.Inputs);
        Assert.Equal(original, model.ToByteArray());

        var mutable = new OnnxGraph(model, inputs, new(null), default,
            mutableOutputs: new HashSet<string>(StringComparer.Ordinal) { "shape" });
        Assert.Null(Assert.Single(mutable.Nodes).Semantics);
        model.Graph.Input.Add(Tensor("shape", 7, parameter.Dims[0]));
        var overridable = new OnnxGraph(model, inputs, new(null), default);
        Assert.Null(Assert.Single(overridable.Nodes).Semantics);
    }

    [Fact]
    public void ExplicitShapeFeedIsNeverFoldedIntoTheDescriptor()
    {
        var (model, parameter) = Create(OperationKind.Reshape);
        model.Graph.Input.Add(Tensor("shape", 7, parameter.Dims[0]));
        var inputs = TensorLayout.ReadInputs([Input("x", new float[] { 1, 2 }, 1, 2),
            Input("shape", parameter.Int64Data.ToArray(), 2)]);
        var graph = new OnnxGraph(model, inputs, new(null), default);
        Assert.Null(Assert.Single(graph.Nodes).Semantics);
    }

    private static (ModelProto Model, TensorProto Parameter) Create(OperationKind operation)
    {
        var model = Model();
        long[] shape = operation switch
        {
            OperationKind.Reshape => [2, 1],
            OperationKind.Expand => [3, 2],
            OperationKind.Squeeze => [0],
            OperationKind.Unsqueeze => [1],
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        var parameter = new TensorProto { Name = "shape", DataType = 7, Dims = { shape.Length }, Int64Data = { shape } };
        model.Graph.Input.Add(Tensor("x", 1, 1, 2));
        model.Graph.Node.Add(Op(operation.ToString(), ["x", "shape"], "y"));
        model.Graph.Output.Add(operation switch
        {
            OperationKind.Squeeze => Tensor("y", 1, 2),
            OperationKind.Unsqueeze => Tensor("y", 1, 1, 1, 2),
            _ => Tensor("y", 1, shape[0], shape[1])
        });
        return (model, parameter);
    }
}
