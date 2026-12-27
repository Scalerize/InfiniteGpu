using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Operators;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class TensorCollectiveTests
{
    [Theory]
    [InlineData(Exchange.Split)]
    [InlineData(Exchange.Broadcast)]
    [InlineData(Exchange.Sum)]
    [InlineData(Exchange.Concatenate)]
    [InlineData(Exchange.Gather)]
    [InlineData(Exchange.ReduceScatter)]
    [InlineData(Exchange.AllToAll)]
    public void TheTransposeRestoresTheInnerProductOnUnevenShards(Exchange operation)
    {
        int[] shape = [2, 7, 3, 5];
        int[] widths = [2, 1, 4];
        var plan = operation switch
        {
            Exchange.Split or Exchange.Concatenate => TensorCollective.Concatenate(shape, 1, widths, owner: 2),
            Exchange.Sum or Exchange.Broadcast => TensorCollective.Sum(210, 3, owner: 1),
            Exchange.Gather or Exchange.ReduceScatter => TensorCollective.Gather(shape, -3, widths),
            _ => TensorCollective.AllToAll(shape, 1, widths, -1, [1, 2, 1, 1])
        };
        if (plan.Operation != operation) plan = plan.Adjoint();
        var reverse = plan.Adjoint();
        Assert.Equal(operation, plan.Operation);
        Assert.Equal(operation.Adjoint(), reverse.Operation);
        Assert.Equal(plan.Movements.ToArray(), reverse.Adjoint().Movements.ToArray());
        var x = Data(plan.Inputs, 41);
        var dy = Data(plan.Outputs, 85);
        var y = Run(plan, x, 11);
        var dx = Run(reverse, dy, 13);
        Assert.Equal(Dot(x, dx), Dot(y, dy));
        Assert.Equal(Flatten(y), Flatten(Run(plan, x, 1)));
    }

    [Fact]
    public void GatherAndScatterAddAllIncomingDerivativesOnce()
    {
        var gather = TensorCollective.Gather([2, 5], 1, [1, 3, 1]);
        var assembled = Run(gather, [[1, 6], [2, 3, 4, 7, 8, 9], [5, 10]], 2);
        Assert.All(assembled, values => Assert.Equal(Enumerable.Range(1, 10).Select(i => (float)i), values));
        var contributions = assembled.Select((block, i) => block.Select(value => value * (i + 1)).ToArray()).ToArray();
        var gradient = Run(gather.Adjoint(), contributions, 4);
        Assert.Equal([6f, 36f], gradient[0]);
        Assert.Equal([12f, 18f, 24f, 42f, 48f, 54f], gradient[1]);
        Assert.Equal([30f, 60f], gradient[2]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FourCompleteShardsRebalanceOntoThreeWithoutReorderingOrDroppingAnyElement(bool swapAxes)
    {
        int[] dims = [3, 7, 2, 9];
        int[] before = [2, 1, 1, 3];
        int[] after = swapAxes ? [5, 3, 1] : [1, 4, 2];
        int axis = swapAxes ? 3 : 1;
        var source = TensorCollective.Concatenate(dims, 1, before);
        var change = TensorCollective.AllToAll(dims, 1, before, axis, after);
        var result = TensorCollective.Concatenate(dims, axis, after);
        var original = Enumerable.Range(1, 3 * 7 * 2 * 9).Select(i => (float)i).ToArray();
        var shards = Run(source.Adjoint(), [original, [], [], []], 17);
        var moved = Run(change, shards, 7);
        Assert.Empty(moved[3]);
        Assert.Equal(original, Run(result, moved[..3], 5)[0]);
        Assert.Equal(Flatten(shards), Flatten(Run(change.Adjoint(), moved, 3)));
        Assert.Equal(original.Length, change.Movements.Sum(m => m.Read.Elements));
    }

    [Fact]
    public void RedistributionNeverRequiresADenseGlobalArray()
    {
        int[] dimensions = [65536, 65536];
        int[] widths = Enumerable.Repeat(8192, 8).ToArray();
        var plan = TensorCollective.AllToAll(dimensions, 0, widths, 1, widths);
        Assert.All(plan.Inputs, elements => Assert.Equal(1 << 29, elements));
        Assert.All(plan.Outputs, elements => Assert.Equal(1 << 29, elements));
        Assert.Equal(1L << 32, plan.Movements.Sum(move => (long)move.Read.Elements));
        Assert.Throws<InvalidDataException>(() => TensorCollective.Gather(dimensions, 0, widths));
        Assert.Throws<InvalidDataException>(() => TensorCollective.AllToAll(dimensions, 0, widths, 1, [1, 65535]));
        Assert.Throws<InvalidDataException>(() => TensorCollective.Gather([int.MaxValue, int.MaxValue, 1], 2, [1]));
    }

    [Fact]
    public void InvalidRankAndTileDeclarationsAreRejectedBeforeWriting()
    {
        Assert.Throws<InvalidDataException>(() => TensorCollective.Gather([4, 7], 1, [2, 4]));
        Assert.Throws<InvalidDataException>(() => TensorCollective.Gather([4, 7], 1, [2, 6]));
        Assert.Throws<InvalidDataException>(() => TensorCollective.Gather([4, 7], -3, [1, 3]));
        Assert.Throws<InvalidDataException>(() => TensorCollective.Concatenate([4, 7], 0, [1, 0, 3]));
        Assert.Throws<InvalidDataException>(() => TensorCollective.Sum(32, 3, owner: 3));
        Assert.Throws<InvalidDataException>(() => new TensorRegion(3, 4, 3, 2));
        var region = new TensorRegion(2, 3, 1, 2);
        float[] destination = [1, 2, 3, 4, 5, 6];
        Assert.Throws<InvalidDataException>(() => TensorTiles.Merge(region, destination, [1, 1], Exchange.Sum, 3));
        Assert.Throws<InvalidDataException>(() => TensorTiles.Pack(region, destination, new float[1], 4));
        Assert.Throws<InvalidDataException>(() => TensorTiles.Merge(region, destination, [1], Exchange.Split, 2));
        Assert.Throws<ArithmeticException>(() => TensorTiles.Merge(region, destination, [float.NaN], Exchange.Concatenate));
        Assert.Equal([1f, 2f, 3f, 4f, 5f, 6f], destination);
    }

    private static float[][] Data(IReadOnlyList<int> sizes, int seed)
    {
        var rng = new Random(seed);
        return sizes.Select(n => Enumerable.Range(0, n).Select(_ => rng.Next(-10, 11) / 8f).ToArray()).ToArray();
    }

    private static float[] Flatten(float[][] shards) => shards.SelectMany(values => values).ToArray();
    private static double Dot(float[][] x, float[][] y) =>
        Flatten(x).Zip(Flatten(y), (a, b) => (double)a * b).Sum();

    private static float[][] Run(TensorCollective plan, float[][] inputs, int frameSize)
    {
        Assert.Equal(plan.Inputs.ToArray(), inputs.Select(v => v.Length).ToArray());
        var outputs = plan.Outputs.Select(count => new float[count]).ToArray();
        var scratch = new float[frameSize];
        foreach (var m in plan.Movements)
        for (int position = 0; position < m.Read.Elements; position += frameSize)
        {
            var tile = scratch.AsSpan(0, Math.Min(frameSize, m.Read.Elements - position));
            TensorTiles.Pack(m.Read, inputs[m.Sender], tile, position);
            TensorTiles.Merge(m.Write, outputs[m.Receiver], tile,
                plan.Reduces ? Exchange.Sum : Exchange.Concatenate, position);
        }
        return outputs;
    }
}
