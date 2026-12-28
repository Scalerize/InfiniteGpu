using InfiniteGPU.Compute.Operators;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.LiteRTTests;

internal sealed partial record Fixture
{
    private static IEnumerable<Fixture> Convolutions()
    {
        yield return new("phone-conv", new([F(1, 1, 3, 3), F(1, 1, 2, 2)],
            [new(new Convolution(2, 1, false, [], [], []), [0, 1])], [2], 4096),
            [Data(1, 2, 3, 4, 5, 6, 7, 8, 9), Data(-1, -1, 1, 0)], [[1, 0, -2, -3]]);
        yield return new("batched-conv", new([F(2, 2, 1, 2), F(3, 2, 1, 1), F(3)],
            [new(new Convolution(2, 1, true, [], [], [], PaddingMode.Valid), [0, 1, 2])], [3], 4096),
            [Data(1, 2, 3, 4, -1, 2, 1, -2), Data(1, 2, -1, 3, 2, -2), Data(1, -1, 2)],
            [[8, 11, 7, 9, -2, -2, 2, -1, 3, -9, -2, 10]]);
        yield return new("dilated-conv", new([F(1, 2, 3, 4), F(1, 2, 2, 2)],
            [new(new Convolution(2, 1, false, [2, 1], [], [1, 2]), [0, 1])], [2], 4096),
            [Data(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24),
                Data(1, 2, 3, 4, 0, 0, 1, -1)], [[48, 58]]);
        foreach (var mode in new[] { PaddingMode.SameUpper, PaddingMode.Explicit })
        {
            long[] pads = mode == PaddingMode.Explicit ? [0, 0, 1, 1] : [];
            yield return new("same-conv-" + mode, new([F(1, 1, 2, 3), F(1, 1, 2, 2)],
                [new(new Convolution(2, 1, false, [], pads, [], mode), [0, 1]),
                 new(new TensorOperation(OperationKind.Neg), [2])], [3], 4096),
                [Data(1, 2, 3, 4, 5, 6), Data(1, 1, 1, 1)], [[-12, -16, -9, -9, -11, -6]]);
        }
    }

    private static void RejectConvolutions(Action<TensorRegion> reject)
    {
        reject(new([F(1, 1, 3, 3, 3), F(1, 1, 2, 2, 2)],
            [new(new Convolution(3, 1, false, [], [], []), [0, 1])], [2], 1024));
        foreach (var unsupported in new ConvolutionOperation[]
        {
            new Convolution(2, 1, false, [], [1, 1, 0, 0], []),
            new Convolution(2, 1, false, [], [], [], PaddingMode.SameLower),
            new Convolution(2, 1, false, [1, 65537], [], []),
            new TransposedConvolution(2, 1, false, [], [], [], [])
        })
            reject(new([F(1, 1, 3, 3), F(1, 1, 2, 2)], [new(unsupported, [0, 1])], [2], 512));
        // The serialized tensors fit. An im2col staging buffer would exceed the conversion limit.
        reject(new([F(1, 8, 128, 128), F(1, 8, 5, 5)],
            [new(new Convolution(2, 1, false, [], [], []), [0, 1])], [2], 1 << 20));
    }
}
