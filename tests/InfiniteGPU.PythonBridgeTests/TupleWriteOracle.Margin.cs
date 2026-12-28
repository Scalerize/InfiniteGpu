using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int MarginCases = 10;
    internal const int MarginWrites = 5;
    internal static bool IsMargin(LibrarySchema schema) => schema.Name is
        "multi_margin_loss" or "multi_margin_loss_backward" or "multilabel_margin_loss" or
        "multilabel_margin_loss_forward" or "multilabel_margin_loss_backward";

    private static Sample MarginCase(LibrarySchema schema)
    {
        var scores = F([2, 4], 1, 2, -1, 0, 0, 1, 1, -1);
        var classes = I([2], 0, 3);
        var targets = I([2, 4], 0, 2, -1, -1, 3, 1, -1, -1);
        var mask = F([2, 4], 1, 0, 1, 0, 0, 1, 0, 1);
        var weights = F([4], .5f, 1, 1, 2);
        var delta = F([2], 2, -1);
        var none = new AtenInteger("reduction", 0);
        var options = new AtenArguments(new AtenInteger("p", 2), new AtenNumber("margin", 1), none);
        return schema.Name switch
        {
            "multi_margin_loss" => new([scores, classes, weights], options, [F([2], .5f, 11)]),
            "multi_margin_loss_backward" => new([delta, scores, classes, weights], options,
                [F([2, 4], -1, 1, 0, 0, -2, -3, -3, 8)]),
            "multilabel_margin_loss" => new([scores, targets], new(none), [F([2], 2, 1.5f)]),
            "multilabel_margin_loss_forward" => new([scores, targets], new(none), [F([2], 2, 1.5f), mask]),
            "multilabel_margin_loss_backward" => new([delta, scores, targets, mask], new(none),
                [F([2, 4], -.5f, 1, -1, .5f, -.25f, .25f, -.5f, .5f)]),
            _ => throw new InvalidDataException("Unknown margin objective.")
        };
    }
}
