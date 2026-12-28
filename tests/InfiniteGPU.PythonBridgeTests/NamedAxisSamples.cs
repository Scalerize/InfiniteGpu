using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class NamedAxisOracle
{
    private static FxTensor F(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static FxTensor I(int[] shape, params long[] values) =>
        new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static FxTensor[] Inputs(LibrarySchema schema)
    {
        var x = F([2, 3], 3, 1, 2, 6, 4, 5);
        var indices = I([2], 2, 0);
        var matrix = I([2, 2], 2, 0, 0, 1);
        var source = F([2, 2], 10, 20, 30, 40);
        return schema.Name switch
        {
            "align_tensors" => [x, F([3], 7, 8, 9)],
            "cat" or "concat" or "concatenate" => [x, F([2, 1], 7, 8)],
            "squeeze" or "squeeze_" => [F([2, 1], 3, 6)],
            "mode" => [F([2, 3], 3, 1, 1, 6, 4, 4)],
            "all" or "any" => [F([2, 3], 0, 0, 1, 1, 1, 1)],
            "gather" => [x, matrix],
            "index_add" or "index_copy" or "index_copy_" => [x, indices, source],
            "index_select" => [x, indices],
            "index_fill" or "index_fill_" => schema.Overload.EndsWith("_Tensor", StringComparison.Ordinal)
                ? [x, indices, F([], 7)] : [x, indices],
            "scatter" when schema.Overload == "dimname_value" => [x, matrix],
            "scatter" or "scatter_add" => [x, matrix, source],
            _ => [x]
        };
    }

    private static AtenArguments Parameters(LibrarySchema schema)
    {
        var result = new List<AtenArgument>();
        foreach (var attr in schema.Attributes)
        {
            if (!attr.Required && attr.Name is not ("dim" or "names" or "correction")) continue;
            AtenArgument argument = attr.Name switch
            {
                "names" when schema.Name == "unflatten" => new AtenDimensionList("names", ["H", "W"]),
                "names" when schema.Name is "rename" or "rename_" => new AtenDimensionList("names", ["H", "W"]),
                "names" when schema.Name == "align_to" => new AtenDimensionList("names", ["C", "T", "N"]),
                "names" => new AtenDimensionList("names", ["N", "C"]),
                "order" => new AtenDimensionList("order", ["C", "T"]),
                "ellipsis_idx" => new AtenInteger("ellipsis_idx", 2),
                "dim" when attr.Type.Contains("List", StringComparison.Ordinal) => new AtenDimensionList("dim", ["C"]),
                "dim" => new AtenText("dim", "C"),
                "dim0" => new AtenText("dim0", "N"),
                "dim1" when schema.Name == "diagonal" => new AtenText("dim1", "N"),
                "dim1" or "dim2" => new AtenText(attr.Name, "C"),
                "start_dim" or "end_dim" when attr.Type == "int" => new AtenInteger(attr.Name, attr.Name == "start_dim" ? 0 : 1),
                "start_dim" or "end_dim" => new AtenText(attr.Name, attr.Name == "start_dim" ? "N" : "C"),
                "out_dim" or "outdim" => new AtenText(attr.Name, "T"),
                "dims" => new AtenDimensionList("dims", ["N", "C"]),
                "size" => new AtenIntegers("size", [2, 3]),
                "sizes" => new AtenIntegers("sizes", [1, 3]),
                "k" or "p" => new AtenInteger(attr.Name, 2),
                "index" or "correction" => new AtenInteger(attr.Name, 1),
                "value" => new AtenNumber("value", 7),
                "stable" => new AtenFlag("stable", true),
                "keepdim" => new AtenFlag("keepdim", false),
                "dtype" => new AtenType("dtype", ScalarType.Float32),
                _ => throw new InvalidDataException($"Missing attribute {attr.Name}.")
            };
            result.Add(argument);
        }
        return new([.. result]);
    }

    private static string[] ExpectedNames(string name) => name switch
    {
        "rename" or "rename_" => ["H", "W"],
        "align_as" or "align_to" => ["C", "T", "N"],
        "diagonal" or "flatten" => ["T"],
        "unflatten" => ["N", "H", "W"],
        "transpose" => ["C", "N"],
        "select" or "squeeze" or "squeeze_" or "unbind" or "prod" or "mean" or "sum" or "std" or "var" or
        "std_mean" or "var_mean" or "logsumexp" or "all" or "any" or "max" or "min" or "median" or "mode" or
        "nanmedian" or "norm" or "kthvalue" => ["N"],
        _ => ["N", "C"]
    };

    private static FxTensor[] Expected(string name)
    {
        var x = F([2, 3], 3, 1, 2, 6, 4, 5);
        var indices = I([2, 3], 1, 2, 0, 1, 2, 0);
        var ones = F([2], 1, 1);
        float sum = 1 + MathF.Exp(-1) + MathF.Exp(-2);
        float log = MathF.Log(sum);
        float b = 1 / sum, c = MathF.Exp(-2) / sum, d = MathF.Exp(-1) / sum;
        float ab = MathF.Log(1 + MathF.Exp(-2));
        return name switch
        {
            "empty" or "refine_names" or "rename" or "rename_" => [x],
            "align_as" or "align_to" => [F([3, 1, 2], 3, 6, 1, 4, 2, 5)],
            "align_tensors" => [x, F([1, 3], 7, 8, 9)],
            "cat" or "concat" or "concatenate" => [F([2, 4], 3, 1, 2, 7, 6, 4, 5, 8)],
            "diagonal" => [F([2], 3, 4)],
            "flatten" => [x with { Shape = [6] }],
            "unflatten" => [x with { Shape = [2, 1, 3] }],
            "squeeze" or "squeeze_" => [F([2], 3, 6)],
            "transpose" => [F([3, 2], 3, 6, 1, 4, 2, 5)],
            "unbind" => [F([2], 3, 6), F([2], 1, 4), F([2], 2, 5)],
            "select" => [F([2], 1, 4)],
            "gather" => [F([2, 2], 2, 3, 6, 4)],
            "index_select" => [F([2, 2], 2, 3, 5, 6)],
            "index_add" => [F([2, 3], 23, 1, 12, 46, 4, 35)],
            "index_copy" or "index_copy_" => [F([2, 3], 20, 1, 10, 40, 4, 30)],
            "index_fill" or "index_fill_" => [F([2, 3], 7, 1, 7, 7, 4, 7)],
            "scatter_value" => [F([2, 3], 7, 1, 7, 7, 7, 5)],
            "scatter" => [F([2, 3], 20, 1, 10, 30, 40, 5)],
            "scatter_add" => [F([2, 3], 23, 1, 12, 36, 44, 5)],
            "log_softmax" => [F([2, 3], -log, -2 - log, -1 - log, -log, -2 - log, -1 - log)],
            "softmax" => [F([2, 3], b, c, d, b, c, d)],
            "norm" => [F([2], MathF.Sqrt(14), MathF.Sqrt(77))],
            "all" => [new(FxElementType.Bool, [2], [0, 1])],
            "any" => [new(FxElementType.Bool, [2], [1, 1])],
            "cummin" => [F([2, 3], 3, 1, 1, 6, 4, 4), I([2, 3], 0, 1, 1, 0, 1, 1)],
            "cummax" => [F([2, 3], 3, 3, 3, 6, 6, 6), I([2, 3], 0, 0, 0, 0, 0, 0)],
            "cumsum" or "cumsum_" => [F([2, 3], 3, 4, 6, 6, 10, 15)],
            "cumprod" or "cumprod_" => [F([2, 3], 3, 3, 6, 6, 24, 120)],
            "logcumsumexp" => [F([2, 3], 3, 3 + ab, 3 + log, 6, 6 + ab, 6 + log)],
            "logsumexp" => [F([2], 3 + log, 6 + log)],
            "max" => [F([2], 3, 6), I([2], 0, 0)],
            "min" => [F([2], 1, 4), I([2], 1, 1)],
            "mode" => [F([2], 1, 4), I([2], 2, 2)],
            "median" or "nanmedian" or "kthvalue" => [F([2], 2, 5), I([2], 2, 2)],
            "argsort" => [indices],
            "sort" => [F([2, 3], 1, 2, 3, 4, 5, 6), indices],
            "std" or "var" => [ones],
            "std_mean" or "var_mean" => [ones, F([2], 2, 5)],
            "mean" => [F([2], 2, 5)],
            "sum" => [F([2], 6, 15)],
            "prod" => [F([2], 6, 120)],
            _ => throw new InvalidDataException($"Missing expected values for {name}.")
        };
    }
}
