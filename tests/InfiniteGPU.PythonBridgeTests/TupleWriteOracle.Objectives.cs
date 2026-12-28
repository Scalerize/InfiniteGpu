using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int ObjectiveCases = 13;
    internal const int ObjectiveWrites = 5;

    internal static bool IncludesObjective(LibrarySchema schema) => schema.Name is
        "log_sigmoid_forward" or "native_dropout" or "_prelu_kernel_backward" or "infinitely_differentiable_gelu_backward" or
        "msort" or "binary_cross_entropy" or "binary_cross_entropy_backward" or "_grad_sum_to_size";

    private static Sample ObjectiveSample(LibrarySchema schema)
    {
        var input = F([2, 2], 2, 0, -4, 3);
        var zeros = F([2, 2], 0, -0f, 0, 0);
        var probability = F([2, 2], 0, .5f, .5f, 1);
        var target = F([2, 2], 1, 0, 1, 0);
        var weight = F([2, 2], 1, 2, 1, .5f);
        float log = MathF.Log(2);
        return schema.Name switch
        {
            "log_sigmoid_forward" => new([zeros], new(), [F([2, 2], -log, -log, -log, -log), F([2, 2], 1, 1, 1, 1)]),
            "native_dropout" => new([input], new(new AtenNumber("p", .75), new AtenFlag("train", false)),
                [input, new(FxElementType.Bool, [2, 2], [1, 1, 1, 1])]),
            "infinitely_differentiable_gelu_backward" => new([input, zeros], new(), [F([2, 2], 1, 0, -2, 1.5f)]),
            "_prelu_kernel_backward" => new([weight, input, F([2], .5f, .25f)], new(),
                [F([2, 2], 1, .5f, .5f, .5f), F([2, 2], 0, 0, -4, 0)]),
            "msort" => new([input], new(), [F([2, 2], -4, 0, 2, 3)]),
            "binary_cross_entropy" => new([probability, target, weight], new(new AtenInteger("reduction", 0)),
                [F([2, 2], 100, 2 * log, log, 50)]),
            "binary_cross_entropy_backward" => new([F([], 2), probability, target, weight],
                new(new AtenInteger("reduction", 1)), [F([2, 2], -.5e12f, 2, -1, .25e12f)]),
            "_grad_sum_to_size" => new([input], new(new AtenIntegers("size", [2])), [F([2], -2, 3)]),
            _ => throw new InvalidDataException("Unknown objective.")
        };
    }
}
