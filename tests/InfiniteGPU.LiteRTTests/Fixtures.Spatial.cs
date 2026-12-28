using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.LiteRTTests;

internal sealed partial record Fixture
{
    private static IEnumerable<Fixture> Spatial()
    {
        yield return new("temporal", new([F(1, 1, 5), F(1, 1, 2)], [
            new(new Convolution(1, 1, false, [], [], []), [0, 1]),
            new(new Pooling(AveragePool, [2], [2], [], []), [2])], [2, 3], 4096),
            [Data(1, 2, 3, 4, 5), Data(2, -1)], [[0, 1, 2, 3], [.5f, 2.5f]]);
        yield return new("grouped", new([F(1, 4, 1, 2), F(4, 2, 1, 1)], [
            new(new Convolution(2, 2, false, [], [], []), [0, 1])], [2], 4096),
            [Data(1, 2, 3, 4, 5, 6, 7, 8), Data(2, 3, 1, -1, 1, 1, -2, 2)],
            [[11, 16, -2, -2, 12, 14, 4, 4]]);
        yield return new("depthwise", new([F(1, 2, 2, 2), F(4, 1, 1, 2), F(4)], [
            new(new Convolution(2, 2, true, [], [], []), [0, 1, 2])], [3], 4096),
            [Data(1, 2, 3, 4, 10, 20, 30, 40), Data(2, 1, -1, 2, 1, 1, 1, -1), Data(1, -1, 2, -2)],
            [[5, 11, 2, 4, 32, 72, -12, -12]]);
        yield return new("depthwise-dilated", new([F(1, 2, 1, 4), F(2, 1, 1, 2)], [
            new(new Convolution(2, 2, false, [], [], [1, 2]), [0, 1])], [2], 4096),
            [Data(1, 2, 3, 4, 10, 20, 30, 40), Data(2, 1, 1, -1)], [[5, 8, -20, -20]]);
        yield return new("window", new([F(1, 1, 2, 3)], [
            new(new Pooling(AveragePool, [2, 2], [2, 2], [0, 0, 0, 1], []), [0]),
            new(new Pooling(MaxPool, [2, 2], [1, 1], [], []), [0])], [1, 2], 4096),
            [Data(1, 2, 3, 4, 5, 6)], [[3, 4.5f], [5, 6]]);
        yield return new("resize", new([F(1, 1, 1, 2)], [
            new(new NearestResize(4, [1, 2], false, [2, 3]), [0]),
            new(new LinearResize(4, [1, 4], true, false, [2, 3]), [0]),
            new(new LinearResize(4, [1, 3], true, true, [2, 3]), [0])], [1, 2, 3], 4096),
            [Data(2, 6)], [[2, 2, 6, 6], [2, 3, 5, 6], [2, 4, 6]]);
        yield return new("resize-temporal", new([F(1, 1, 2)], [
            new(new LinearResize(3, [2], false, false, [-1]), [0])], [1], 4096),
            [Data(-4, 4)], [[-4, -2, 2, 4]]);
        foreach (var order in new[] { BlockOrder.Crd, BlockOrder.Dcr })
        {
            float[] data = [1, 2, 3, 4, 5, 6, 7, 8];
            yield return new("blocks-" + order, new([F(1, 8, 1, 1)], [
                new(new ChannelRearrangement(DepthToSpace, 2, order), [0]),
                new(new ChannelRearrangement(SpaceToDepth, 2, order), [1]),
                new(new ChannelRearrangement(ChannelShuffle, 2), [2])], [1, 2, 3], 4096),
                [Data(data)], [order == BlockOrder.Crd ? data : [1, 3, 5, 7, 2, 4, 6, 8],
                    data, [1, 5, 2, 6, 3, 7, 4, 8]]);
        }
        yield return new("borders", new([F(2, 2)], [
            new(new TensorPadding([1, 0, 0, 1]), [0]),
            new(new TensorPadding([0, 1, 0, 0], BorderMode.Constant, -2), [0]),
            new(new TensorPadding([0, 1, 1, 0], BorderMode.Reflect), [0])], [1, 2, 3], 4096),
            [Data(1, 2, 3, 4)], [[0, 0, 0, 1, 2, 0, 3, 4, 0], [-2, 1, 2, -2, 3, 4], [2, 1, 2, 4, 3, 4, 2, 1, 2]]);
    }
}
