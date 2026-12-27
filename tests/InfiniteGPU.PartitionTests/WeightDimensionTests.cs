using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class WeightDimensionTests
{
    private static ModelProto Frozen(string op, string value = "w")
    {
        var model = Model("dimensions");
        model.Graph.Initializer.Add(new TensorProto
        {
            Name = "w", Dims = { 7, 3, 5, 2 }, DataType = 1,
            DataLocation = TensorProto.Types.DataLocation.External
        });
        if (value != "w")
            model.Graph.Node.Add(Op("Transpose", ["w"], value));
        model.Graph.Node.Add(Op(op, [value], "dimensions"));
        return model;
    }

    [Fact]
    public void ReadsAClampedSubsequenceOfATransposedDirectory()
    {
        var model = Frozen("Shape", "logical");
        var node = model.Graph.Node.Last();
        node.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "start", I = -3 });
        node.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "end", I = -1 });
        WeightDimensions.Fold(model, default);
        Assert.Equal("Constant", node.OpType);
        Assert.Empty(node.Input);
        Assert.Equal([5L, 3L], Assert.Single(node.Attribute).T.Int64Data);
    }

    [Fact]
    public void CountsElementsAndPreservesScalars()
    {
        var model = Frozen("Size");
        WeightDimensions.Fold(model, default);
        var node = model.Graph.Node.Single();
        Assert.Equal("Constant", node.OpType);
        var scalar = Assert.Single(node.Attribute).T;
        Assert.Empty(scalar.Dims);
        Assert.Equal(210L, Assert.Single(scalar.Int64Data));
    }

    [Fact]
    public void NeverFoldsAValueWhichCanBeOverridden()
    {
        var model = Frozen("Shape");
        model.Graph.Input.Add(Tensor("w", 1, "n", 3, 5, 2));
        WeightDimensions.Fold(model, default);
        Assert.Equal("Shape", Assert.Single(model.Graph.Node).OpType);
    }

    [Fact]
    public void DoesNotSilentlyRemoveUnsupportedAttributes()
    {
        var model = Frozen("Shape");
        model.Graph.Node[0].Attribute.Add(new AttributeProto { Name = "unknown", I = 2 });
        Assert.Throws<InvalidDataException>(() => WeightDimensions.Fold(model, default));
    }
}
