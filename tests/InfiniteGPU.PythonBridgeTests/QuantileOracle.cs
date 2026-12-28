using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class QuantileOracle
{
    internal const int Count = 74;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "quantiles", Count,
            schema => !schema.WritesState && AtenOperations.Kind(schema) == OperationKind.Quantile, Cases);

    internal static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        if (schema.Name is "median" or "nanmedian")
        {
            var even = new TensorCase([Float([4], 5, 1, 7, 3)], new(), [3], []);
            yield return even;
            yield return even with { Functional = true };
            yield return new([Float([5], 2, 8, 2, 2, 4)], new(), [2], []);
            yield return new([Float([5], float.NaN, -6, 9, 1, 4)], new(),
                [schema.Name == "nanmedian" ? 1 : float.NaN], []);
            yield return new([Float([2, 2], float.NaN, float.NaN, float.NaN, float.NaN)], new(), [float.NaN], []);
            yield return new([Float([2], float.PositiveInfinity, float.NegativeInfinity)], new(),
                [float.NegativeInfinity], []);
            yield break;
        }
        bool ignore = schema.Name == "nanquantile";
        bool scalar = schema.Overload == "scalar";
        var q = Float([], .25f);
        var finite = Float([2, 4], 6, 0, 4, 2, 8, 14, 12, 10);
        var missing = Float([4, 2], 6, float.NaN, 0, 8, 4, 2, 2, 4);
        foreach (var method in new[] { "linear", "lower", "higher", "nearest", "midpoint" })
        {
            float[] a = method switch
            {
                "linear" => [1.5f, 3, 4.5f],
                "lower" => [0, 2, 4],
                "higher" => [2, 4, 6],
                "nearest" => [2, 4, 4],
                _ => [1, 3, 5]
            };
            float[] b = !ignore ? [float.NaN, float.NaN, float.NaN] : method switch
            {
                "lower" => [2, 4, 4],
                "higher" => [4, 4, 8],
                "nearest" => [2, 4, 8],
                _ => [3, 4, 6]
            };
            var ordinary = new TensorCase(scalar ? [finite] : [finite, q], Arguments(-1, true),
                [a[0], a[0] + 8], [2, 1]);
            yield return ordinary;
            if (method == "linear") yield return ordinary with { Functional = true };
            if (method == "lower")
            {
                var extremes = Float([4], 0, float.PositiveInfinity, 2, float.NegativeInfinity);
                yield return new(scalar ? [extremes] : [extremes, q], Arguments(-1, false),
                    [float.NegativeInfinity], []);
            }
            yield return new(scalar ? [missing] : [missing, q], Arguments(0, false), [a[0], b[0]], [2]);
            if (!scalar)
                yield return new([missing, Float([3], .25f, .5f, .75f)], Arguments(0, false),
                    [a[0], b[0], a[1], b[1], a[2], b[2]], [3, 2]);

            AtenArguments Arguments(int axis, bool keep)
            {
                List<AtenArgument> args = [new AtenInteger("dim", axis), new AtenFlag("keepdim", keep),
                    new AtenText("interpolation", method)];
                if (scalar) args.Add(new AtenNumber("q", .25));
                return new([.. args]);
            }
        }
        var empty = Float([2, 1], float.NaN, float.NaN);
        yield return new(scalar ? [empty] : [empty, q], scalar ? new(new AtenNumber("q", .25)) : new(),
            [float.NaN], []);

        static FxTensor Float(int[] shape, params float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }
}
