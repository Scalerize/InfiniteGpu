using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class OperatorShapeTests
{
    private static NodeProto Microsoft(string name, string[] inputs, params AttributeProto[] options)
    {
        var node = Op(name, inputs, "hidden");
        node.Domain = "com.microsoft";
        node.Attribute.Add(options);
        return node;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AttentionWithGroupedKeys(bool explicitHeads)
    {
        var node = Op("Attention", ["q", "k", "v", "mask"], "hidden");
        if (!explicitHeads) node.Attribute.Add([Number("q_num_heads", 4), Number("kv_num_heads", 2)]);
        Compare(node,
        [
            Data("q", explicitHeads ? [2, 4, 3, 8] : [2, 3, 32]),
            Data("k", explicitHeads ? [2, 2, 5, 8] : [2, 5, 16]),
            Data("v", explicitHeads ? [2, 2, 5, 8] : [2, 5, 16]),
            Data("mask", 1, 1, 3, 5)
        ], explicitHeads ? [2, 4, 3, 8] : [2, 3, 32], 23);
    }

    [Fact]
    public void FusedAttentionWithProjectionAndBias()
    {
        var node = Microsoft("Attention", ["x", "w", "b"], Number("num_heads", 2));
        Compare(node, [Data("x", 1, 3, 16), Data("w", 16, 48), Data("b", 48)], [1, 3, 16]);
    }

    [Fact]
    public void CrossAttentionHasSeparateQueryLength()
    {
        var node = Microsoft("MultiHeadAttention", ["q", "k", "v"], Number("num_heads", 2));
        Compare(node, [Data("q", 2, 5, 16), Data("k", 2, 3, 16), Data("v", 2, 3, 16)], [2, 5, 16]);
    }

    [Fact]
    public void AttentionCacheAndMaskUseTheirOwnAxesAndBudget()
    {
        var node = Op("Attention", ["q", "k", "v", "bias", "pk", "pv"], "hidden", "key", "value", "scores");
        var call = new ShapeCall(new("", "Attention", 23), node,
        [
            new(1, [2, 4, 3, 8]), new(1, [2, 2, 5, 8]), new(1, [2, 2, 5, 6]),
            new(1, [1, 4, 3, 12]), new(1, [2, 2, 7, 8]), new(1, [2, 2, 7, 6])
        ]);
        var rule = OperatorShapes.Standard.Bind(call.Key);
        Assert.Equal([2L, 4, 3, 6], rule.Output(call, 0, null).Dimensions);
        Assert.Equal([2L, 2, 12, 8], rule.Output(call, 1, null).Dimensions);
        Assert.Equal([2L, 2, 12, 6], rule.Output(call, 2, null).Dimensions);
        var scores = rule.Output(call, 3, null);
        Assert.Equal([2L, 4, 3, 12], scores.Dimensions);
        var cost = rule.Estimate!(call);
        Assert.True(cost.WorkspaceBytes >= 2 * scores.ByteCount);
        Assert.Equal(2d * 2 * 4 * 3 * 12 * (8 + 6), cost.Work);
        CheckInvalid(3, new(1, [2, 3, 3, 12]));
        CheckInvalid(3, new(1, [2, 4, 3, 10]));
        CheckInvalid(2, new(1, [2, 2, 5, 7]));
        CheckInvalid(0, new(1, [2, 3, 3, 8]));
        CheckInvalid(5, null);
        CheckInvalid(4, new(1, [2, 2, 6, 8]));

        void CheckInvalid(int index, TensorLayout? replacement)
        {
            var broken = call with { Inputs = [.. call.Inputs] };
            broken.Inputs[index] = replacement;
            Assert.Throws<InvalidOperationException>(() => rule.Output(broken, 0, new(1, [2, 4, 3, 6])));
        }
    }

    [Fact]
    public void GroupedCacheFollowsPastCapacityAndValidLength()
    {
        var node = Microsoft("GroupQueryAttention", ["qkv", "", "", "pk", "pv", "lengths", "total"],
            Number("num_heads", 4), Number("kv_num_heads", 2));
        var call = new ShapeCall(new(node.Domain, node.OpType, 1), node,
            [new(1, [2, 1, 64]), null, null, new(1, [2, 2, 16, 8]), new(1, [2, 2, 16, 8]),
                new(6, [2]), new(6, [1], [6])]);
        var rule = OperatorShapes.Standard.Resolve(call.Key);
        Assert.Equal([2L, 1, 32], rule(call, 0, null).Dimensions);
        Assert.Equal([2L, 2, 16, 8], rule(call, 2, null).Dimensions);
        Assert.Equal([2L, 4, 1, 6], rule(call, 3, null).Dimensions);
        call.Inputs[6] = new(6, [1], [18]);
        Assert.Throws<InvalidOperationException>(() => rule(call, 0, null));
        call.Inputs[6] = new(6, [1]);
        Assert.Throws<NotSupportedException>(() => rule(call, 2, null));
        Assert.Throws<InvalidOperationException>(() => rule(call, 2, new(1, [2, 2, 18, 8])));
        Assert.Equal([2L, 2, 16, 8], rule(call, 2, new(1, [2, 2, 16, 8])).Dimensions);
    }

    [Fact]
    public void ProjectedAttentionKeepsThePairedStateLeadingAxis()
    {
        var node = Microsoft("Attention", ["x", "proj", "b", "", "kv"], Number("num_heads", 2));
        var call = new ShapeCall(new(node.Domain, node.OpType, 1), node,
            [new(1, [3, 5, 32]), new(1, [32, 48]), new(1, [48]), null, new(1, [2, 3, 2, 7, 8])]);
        var rule = OperatorShapes.Standard.Resolve(call.Key);
        Assert.Equal([3L, 5, 16], rule(call, 0, null).Dimensions);
        Assert.Equal([2L, 3, 2, 12, 8], rule(call, 1, null).Dimensions);
        call.Inputs[4] = new(1, [3, 2, 2, 7, 8]);
        Assert.Throws<InvalidOperationException>(() => rule(call, 0, null));
    }
}
