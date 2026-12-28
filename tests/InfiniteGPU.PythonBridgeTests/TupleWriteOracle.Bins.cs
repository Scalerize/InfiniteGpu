using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int HistogramCases = 14;
    internal const int HistogramWrites = 6;
    internal static bool IsHistogram(LibrarySchema schema) => schema.Name is
        "cov" or "corrcoef" or "histogram" or "histc" or "bincount" or "_histogramdd_from_bin_cts" or "_histogramdd_from_bin_tensors";

    private static Sample HistogramCase(LibrarySchema schema)
    {
        var points = F([7], -2, -1, -.5f, 0, 1, 1, 2);
        var weights = F([7], 1, 2, 1, 3, 1, 1, 1);
        var samples = F([5, 2], 0, 0, 0, 3, 2, 4, 2, 0, 2, 1);
        var bins = new AtenInteger("bins", 4);
        var edges = F([5], -2, -1, 0, 1, 2);
        return schema.Name switch
        {
            "cov" => new([F([2, 3], -1, 0, 1, -2, 0, 2)], new(), [F([2, 2], 1, 2, 2, 4)]),
            "corrcoef" => new([F([2, 3], -1, 0, 1, -2, 0, 2)], new(), [F([2, 2], 1, 1, 1, 1)]),
            "histc" => new([points], new(bins, new AtenInteger("min", -2), new AtenInteger("max", 2)),
                [F([4], 1, 2, 1, 3)]),
            "histogram" when schema.Overload.StartsWith("bin_ct", StringComparison.Ordinal) =>
                new([points, weights], new(bins), [F([4], 1, 3, 3, 3), edges]),
            "histogram" => new([points, edges], new(), [F([4], 1, 2, 1, 3), edges]),
            "_histogramdd_from_bin_cts" => new([samples], new(new AtenIntegers("bins", [2, 2])),
                [F([2, 2], 1, 1, 2, 1)]),
            "_histogramdd_from_bin_tensors" => new([samples, F([3], 0, 1, 2), F([3], 0, 2, 4)],
                new(), [F([2, 2], 1, 1, 2, 1)]),
            "bincount" => new([I([7], 3, 2, 3, 5, 2, 0, 2)], new(new AtenInteger("minlength", 7)),
                [I([7], 1, 0, 3, 2, 0, 1, 0)]),
            _ => throw new InvalidDataException("Unknown binning signature.")
        };
    }
}
