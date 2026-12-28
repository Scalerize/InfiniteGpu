using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.LiteRTTests;

internal sealed partial record Fixture
{
    private static IEnumerable<Fixture> Compositions()
    {
        yield return new("vector-matrix", new([F(2), F(2, 2), F(2, 2, 2)], [
            new(new TensorOperation(MatMul), [0, 0]),
            new(new TensorOperation(MatMul), [1, 0]),
            new(new TensorOperation(MatMul), [0, 2]),
            new(new TensorOperation(MatMul), [2, 0])], [3, 4, 5, 6], 4096),
            [Data(2, -1), Data(1, 2, 3, 4), Data(1, 2, 3, 4, 1, 0, 0, 1)],
            [[5], [0, 2], [-1, 0, 2, -1], [0, 2, 2, -1]]);
        yield return new("scaled-gemm", new([F(2, 2), F()], [
            new(new Gemm(false, false, false, alpha: 2), [0, 0]),
            new(new Gemm(false, true, true, alpha: -.5f, beta: 3), [0, 0, 1])], [2, 3], 4096),
            [Data(1, 2, 3, 4), Data(2)], [[14, 20, 30, 44], [3.5f, .5f, .5f, -6.5f]]);
        yield return new("replicate", new([F(2), F(2, 2)], [
            new(new TensorTiling([2, 1]), [0]),
            new(new TensorTiling(2, 0), [1]),
            new(new TensorTiling(2, null), [1]),
            new(new TensorOperation(ExpandLike), [1, 0])], [2, 3, 4, 5], 4096),
            [Data(5, 6), Data(1, 2, 3, 4)], [[5, 6, 5, 6], [1, 2, 1, 2, 3, 4, 3, 4],
                [1, 1, 2, 2, 3, 3, 4, 4], [5, 6, 5, 6]]);
        yield return new("axis", new([F(2, 2)], [
            new(new AxisOperation(Softmax, -2), [0]),
            new(new AxisOperation(LogSoftmax, 0), [0]),
            new(new CumulativeSum(1, exclusive: true, reverse: true), [0]),
            new(new CumulativeSum(0), [0])], [1, 2, 3, 4], 4096),
            [Data(0, 6, MathF.Log(3), 6)], [[.25f, .5f, .75f, .5f],
                [MathF.Log(.25f), MathF.Log(.5f), MathF.Log(.75f), MathF.Log(.5f)],
                [6, 0, 6, 0], [0, 6, MathF.Log(3), 12]]);
        yield return new("norms", new([F(2, 2)], [
            new(new Reduction(ReduceL1, [-1], false), [0]),
            new(new Reduction(ReduceL2, [1], true), [0]),
            new(new Reduction(ReduceSumSquare, [], false), [0]),
            new(new Reduction(ReduceLogSum, [1], false), [0]),
            new(new Reduction(ReduceLogSumExp, [0], false), [0])], [1, 2, 3, 4, 5], 4096),
            [Data(-3, 4, 0, 2)], [[7, 2], [5, 2], [29], [0, MathF.Log(2)],
                [MathF.Log(1 + MathF.Exp(-3)), 4 + MathF.Log(1 + MathF.Exp(-2))]]);
        yield return new("stable-logsumexp", new([F(2, 2)], [
            new(new Reduction(ReduceLogSumExp, [1], true), [0])], [1], 4096),
            [Data(500, 500, -500, -500)], [[500 + MathF.Log(2), -500 + MathF.Log(2)]]);
        yield return new("aggregate", new([F(2, 1), F(2), F()], [
            new(new TensorOperation(Sum), [1, 2, 0]),
            new(new TensorOperation(Mean), [0, 1, 2]),
            new(new TensorOperation(Max), [2, 0, 1]),
            new(new TensorOperation(Min), [0, 2, 1])], [3, 4, 5, 6], 4096),
            [Data(1, 7), Data(-2, 5), Data(3)], [[2, 9, 8, 15], [2f / 3, 3, 8f / 3, 5],
                [3, 5, 7, 7], [-2, 1, -2, 3]]);
        yield return new("angles", new([F(3)], [
            new(new TensorOperation(Rsqrt), [0]), new(new TensorOperation(Log2), [0]),
            new(new TensorOperation(Log10), [0]), new(new TensorOperation(Deg2Rad), [0]),
            new(new TensorOperation(Rad2Deg), [4])], [1, 2, 3, 4, 5], 4096),
            [Data(1, 4, 16)], [[1, .5f, .25f], [0, 2, 4], [0, MathF.Log10(4), MathF.Log10(16)],
                [MathF.PI / 180, MathF.PI / 45, MathF.PI * 4 / 45], [1, 4, 16]]);
        yield return new("truncate", new([F(3), F()], [
            new(new TensorOperation(Trunc), [0]),
            new(new TensorOperation(Frac), [0]),
            new(new TensorOperation(TruncateDivide), [0, 1])], [2, 3, 4], 4096),
            [Data(-3.75f, 0, 2.5f), Data(2)], [[-3, 0, 2], [-.75f, 0, .5f], [-1, 0, 1]]);
        yield return new("weighted", new([F(2, 1), F(2), F(2), F(2)], [
            new(new ScaledAddition(AddCMul, 2), [0, 1, 2]),
            new(new ScaledAddition(AddCDiv, -.5f), [0, 1, 2]),
            new(new TensorOperation(Lerp), [0, 1, 3]),
            new(new TensorOperation(AddRelu), [0, 1])], [4, 5, 6, 7], 4096),
            [Data(-4, 1), Data(2, 8), Data(2, -4), Data(.25f, 1)], [[4, -68, 9, -63], [-4.5f, -3, .5f, 2],
                [-2.5f, 8, 1.25f, 8], [0, 4, 3, 9]]);
        yield return new("gates", new([F(3)], [
            new(new ActivationOperation(Softsign), [0]),
            new(new ActivationOperation(HardSigmoid, .25f, .4f), [0]),
            new(new ActivationOperation(ThresholdedRelu, 1), [0]),
            new(new Swish(.5f), [0])], [1, 2, 3, 4], 4096),
            [Data(-2, 1, 4)], [[-2f / 3, .5f, .8f], [0, .65f, 1], [0, 0, 4],
                [-2 / (1 + MathF.Exp(1)), 1 / (1 + MathF.Exp(-.5f)), 4 / (1 + MathF.Exp(-2))]]);
        yield return new("bounds", new([F(3), F(), F()], [
            new(new Clip(0, 6), [0]), new(new Clip(-1, 1), [0]),
            new(new Clip(-2, 3), [0]), new(new Clip(true, true), [0, 1, 2]),
            new(new Clip(false, false), [0])], [3, 4, 5, 6, 7], 4096),
            [Data(-4, .5f, 7), Data(-3), Data(2)], [[0, .5f, 6], [-1, .5f, 1],
                [-2, .5f, 3], [-3, .5f, 2], [-4, .5f, 7]]);
        yield return new("special-values", new([F(4), F(), F()], [
            new(new TensorOperation(IsFinite), [0]), new(new TensorOperation(IsInf), [0]),
            new(new SignedInfinity(true), [0]), new(new SignedInfinity(false), [0]),
            new(new TensorOperation(Where), [3, 1, 2]), new(new TensorOperation(Where), [4, 1, 2]),
            new(new TensorOperation(Where), [5, 1, 2]), new(new TensorOperation(Where), [6, 1, 2])],
            [7, 8, 9, 10], 4096), [Data(float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0), Data(1), Data(0)],
            [[0, 0, 0, 1], [0, 1, 1, 0], [0, 1, 0, 0], [0, 0, 1, 0]]);
    }
}
