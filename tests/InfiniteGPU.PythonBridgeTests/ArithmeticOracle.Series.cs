using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class ArithmeticOracle
{
    private static string[] RowMethods(LibrarySchema schema) => schema.Name is "segment_reduce" or "_segment_reduce_backward"
        ? ["mean", "max", "min", "prod", "sum"] : [""];

    private static Case SeriesCase(LibrarySchema schema, OperationKind kind, string method = "mean")
    {
        static FxTensor F(int[] shape, params double[] values) =>
            new(FxElementType.Float32, shape, Tensor(FxElementType.Float32, values).Data);
        static FxTensor L(int[] shape, params double[] values) =>
            new(FxElementType.Int64, shape, Tensor(FxElementType.Int64, values).Data);
        var x = F([2, 3], 1, 0, 3, 0, 4, 8);
        var mask = new FxTensor(FxElementType.Bool, [2, 3], [1, 0, 0, 1, 0, 1]);
        var index = L([3], -1, 0, 3);
        var data = F([3], 9, 3, -2);
        var dim = new AtenInteger("dim", -1);
        bool variableStride = schema.Overload == "x";
        switch (kind)
        {
            case OperationKind.MaskedScatter when schema.Name == "masked_select_backward":
                return Build([data, x, mask], new(), F([2, 3], 9, 0, 0, 3, 0, -2));
            case OperationKind.EmbeddingRenorm:
                return Build([F([3, 2], 3, 4, 9, -5, 1, 0), L([3], 2, 0, 0)],
                    new(new AtenNumber("max_norm", 2.5), new AtenNumber("norm_type", 2)),
                    F([3, 2], 1.5, 2, 9, -5, 1, 0));
            case OperationKind.SegmentReduction:
            case OperationKind.SegmentGradient:
                var lengths = L([3], 2, 0, 1);
                var source = F([3, 2], 1, 2, 3, 2, 4, 0);
                var seed = F([3, 2], 2, -4, 7, 9, 5, 6);
                var options = new AtenArguments(new AtenText("reduce", method));
                const double high = double.PositiveInfinity;
                const double low = double.NegativeInfinity;
                const double nan = double.NaN;
                var (result, gradient) = method switch
                {
                    "mean" => (F([3, 2], 2, 2, nan, nan, 4, 0), F([3, 2], 1, -2, 1, -2, 5, 6)),
                    "max" => (F([3, 2], 3, 2, low, low, 4, 0), F([3, 2], 0, -4, 2, -4, 5, 6)),
                    "min" => (F([3, 2], 1, 2, high, high, 4, 0), F([3, 2], 2, -4, 0, -4, 5, 6)),
                    "prod" => (F([3, 2], 3, 4, 1, 1, 4, 0), F([3, 2], 6, -8, 2, -8, 5, 6)),
                    "sum" => (F([3, 2], 4, 4, 0, 0, 4, 0), F([3, 2], 2, -4, 2, -4, 5, 6)),
                    _ => throw new InvalidDataException("Unknown segment method.")
                };
                return kind == OperationKind.SegmentReduction ? Build([source, lengths], options, result)
                    : Build([seed, result, source, lengths], options, gradient);
            case OperationKind.LogCumSumExp:
                double Sum(double a, double b) => Math.Log(Math.Exp(a) + Math.Exp(b));
                return Build([x], new(dim), F([2, 3], 1, Sum(1, 0), Sum(Sum(1, 0), 3),
                    0, Sum(0, 4), Sum(Sum(0, 4), 8)));
            case OperationKind.CumProdGradient:
                return Build([F([2, 3], 1, -2, 3, 1, 1, 1), x, F([2, 3], 1, 0, 0, 0, 0, 0)],
                    new(dim), F([2, 3], 1, 7, 0, 37, 0, 0));
            case OperationKind.Trapezoid:
            case OperationKind.CumTrapezoid:
                var a = variableStride ? new AtenArguments() : new AtenArguments(new AtenNumber("dx", .5));
                var reference = kind == OperationKind.CumTrapezoid
                    ? variableStride ? F([2, 2], .5, 3.5, 2, 14) : F([2, 2], .25, 1, 1, 4)
                    : variableStride ? F([2], 3.5, 14) : F([2], 1, 4);
                return Build(variableStride ? [x, F([3], -1, 0, 2)] : [x], a, reference);
            case OperationKind.Difference:
                return Build([x], new(dim, new AtenInteger("n", 2)), F([2, 1], 4, 0));
            case OperationKind.SumToSize:
                return Build([x], new(new AtenIntegers("size", [1, 3])), F([1, 3], 1, 4, 11));
            case OperationKind.CountNonZero:
                return Build([x], schema.Overload.StartsWith("dim_IntList", StringComparison.Ordinal)
                    ? new(new AtenIntegers("dim", [-1])) : new(dim), L([2], 2, 2));
            case OperationKind.NonZeroStatic:
                return Build([x], new(new AtenInteger("size", 5), new AtenInteger("fill_value", -2)),
                    L([5, 2], 0, 0, 0, 2, 1, 1, 1, 2, -2, -2));
            case OperationKind.TakeFlat:
                return Build([x, index], new(), F([3], 8, 1, 0));
            case OperationKind.PutFlat:
                return Build([x, index, data], new(new AtenFlag("accumulate", true)), F([2, 3], 4, 0, 3, -2, 4, 17));
            case OperationKind.MaskedScatter:
                return Build([x, mask, data], new(), F([2, 3], 9, 0, 3, 3, 4, -2));
            case OperationKind.MaskedScatterGradient:
                return Build([x, mask], new(new AtenIntegers("sizes", [4])), F([4], 1, 0, 8, 0));
            case OperationKind.MaskScale:
                if (schema.Name == "_masked_scale")
                    return Build([x, new(FxElementType.UInt8, [2, 3], [3, 0, 2, 1, 0, 255])],
                        new(new AtenNumber("scale", .5)), F([2, 3], 1.5, 0, 3, 0, 0, 1020));
                return Build([x, mask], new(new AtenNumber("scale", .5)), F([2, 3], .5, 0, 0, 0, 0, 4));
            case OperationKind.ValueSelectionGradient:
                return Build([F([2], 4, 3), L([2], 2, 1)],
                    new(new AtenInteger("dim", 1), new AtenIntegers("sizes", [2, 3]), new AtenFlag("keepdim", false)),
                    F([2, 3], 0, 0, 4, 0, 3, 0));
            default: throw new InvalidDataException("A series signature was not exercised.");
        }

        Case Build(FxTensor[] inputs, AtenArguments args, FxTensor expected)
        {
            bool output = schema.Inputs[^1].Out;
            var slots = Enumerable.Range(0, inputs.Length).ToList();
            var steps = new List<FxStep>();
            if (schema.WritesState || schema.Name == "_no_grad_embedding_renorm_")
            {
                // Every allocation depends only on the operation's own source. A cloned
                // unrelated placeholder would be an undeclared, unconsumed graph input.
                FxAtenCall allocation = expected.Type == inputs[0].Type && expected.Shape.SequenceEqual(inputs[0].Shape)
                    ? new("clone", "", [0], new())
                    : new("new_zeros", "", [0], new(new AtenIntegers("size", expected.Shape.Select(d => (long)d).ToArray()),
                        new AtenType("dtype", expected.Type == FxElementType.Int64 ? ScalarType.Int64 : ScalarType.Float32)));
                steps.Add(new(FxOp.Aten, 0, Call: allocation));
                if (output) slots.Add(inputs.Length);
                else slots[0] = inputs.Length;
            }
            steps.Add(new(FxOp.Aten, slots[0], Call: new(schema.Name, schema.Overload, [.. slots], args)));
            int last = inputs.Length + steps.Count - 1;
            if (schema.WritesState || AtenOperations.MayAliasInput(schema))
            {
                steps.Add(new(FxOp.Aten, last, Call: new("clone", "", [last], new())));
                ++last;
            }
            return new(inputs, new(0, inputs.Length, steps, [last]), expected);
        }
    }
}
