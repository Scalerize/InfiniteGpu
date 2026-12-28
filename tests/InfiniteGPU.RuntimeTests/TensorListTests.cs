using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorListTests
{
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 1]);
    private static readonly TensorSpec Vector = new(ScalarType.Float32, [3]);

    [Theory]
    [InlineData("broadcast_tensors", "", OperationKind.Expand, new long[] { 2, 3 })]
    [InlineData("atleast_1d", "Sequence", OperationKind.Reshape, new long[] { 3 })]
    [InlineData("atleast_2d", "Sequence", OperationKind.Reshape, new long[] { 1, 3 })]
    [InlineData("atleast_3d", "Sequence", OperationKind.Reshape, new long[] { 1, 3, 1 })]
    public void ListPortDependsOnItsTensorAndAllRequiredShapes(string name, string overload,
        OperationKind kind, long[] shape)
    {
        var schema = AtenOperations.Resolve(name, overload)!;
        Assert.True(AtenOperations.IsListView(schema));
        Assert.True(AtenOperations.MayAliasInput(schema));
        var inputs = new[] { Matrix, Vector };
        var projection = AtenOperations.BindCall(schema, inputs, new(), true, 1, 2);
        Assert.Equal(kind, projection.Operation.Kind);
        Assert.Equal(new[] { 1 }, projection.Operands);
        Assert.Equal(shape, projection.Result.Dimensions.ToArray());
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema, inputs, new(), false, 1, 2));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, inputs, new(), true, 1, 1));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, inputs, new(), true, -1, 2));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, inputs, new(), true, 0, 2, [1]));
    }

    [Fact]
    public void TensorReferencesAndFxListWidthsHaveDistinctBounds()
    {
        var schema = AtenOperations.Resolve("broadcast_tensors", "")!;
        var list = new TensorSequence<TensorSpec>([.. Enumerable.Repeat(Vector, 64)]);
        Assert.Same(Vector, list.At(-1));
        var full = list.Insert(Matrix, 0);
        Assert.Equal(65, full.Count);
        Assert.Same(Matrix, full.At(-65));
        Assert.Same(Vector, full.Erase(0).At(0));
        var last = AtenOperations.BindCall(schema, list.Items, new(), true, 63, 64);
        Assert.Equal(new[] { 63 }, last.Operands);
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, full.Items, new(), true, 0, 65));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema,
            [Vector, new TensorSpec(ScalarType.Float32, [2])], new(), true, 0, 2));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema,
            [Vector, new TensorSpec(ScalarType.Int64, [3])], new(), true, 0, 2));
    }
}
