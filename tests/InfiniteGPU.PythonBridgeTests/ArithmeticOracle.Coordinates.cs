using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class ArithmeticOracle
{
    internal const int CoordinateCalls = 16;

    private static bool IsPrivateSelection(LibrarySchema schema) =>
        schema is { Name: "nonzero" or "masked_select", Overload: "out" } ||
        schema.Name is "_unsafe_masked_index" or "_unsafe_masked_index_put_accumulate" or "_efficientzerotensor";

    private static Case MaskedCoordinates(LibrarySchema schema)
    {
        static FxTensor Matrix(FxElementType type, params double[] values) =>
            Tensor(type, values) with { Shape = [2, 2] };
        if (schema.Name is "nonzero" or "masked_select")
        {
            bool coordinates = schema.Name == "nonzero";
            var data = Matrix(FxElementType.Float32, 0, 2, 3, 0);
            FxTensor[] arguments = coordinates ? [data] : [data, Matrix(FxElementType.Bool, 1, 0, 1, 0)];
            int count = arguments.Length;
            FxStep[] graph =
            [
                new(FxOp.Aten, 0, Call: new("new_zeros", "", [0], new(
                    new AtenIntegers("size", coordinates ? [4, 2] : [4]),
                    new AtenType("dtype", coordinates ? ScalarType.Int64 : ScalarType.Float32)))),
                new(FxOp.Aten, 0, Call: new(schema.Name, "out", coordinates ? [0, 1] : [0, 1, 2], new())),
                new(FxOp.Aten, count + 1, Call: new("clone", "", [count + 1],
                    new(new AtenText("memory_format", "contiguous_format"))))
            ];
            return new(arguments, new(0, count, graph, [count + 2]),
                coordinates ? Matrix(FxElementType.Int64, 0, 1, 1, 0) : Tensor(FxElementType.Float32, [0, 3]));
        }
        bool update = schema.Name == "_unsafe_masked_index_put_accumulate";
        FxTensor[] inputs =
        [
            Matrix(FxElementType.Float32, 1, 2, 3, 4),
            Matrix(FxElementType.Bool, 1, 0, 1, 1),
            Matrix(FxElementType.Int64, -1, -2, 1, 0),
            Matrix(FxElementType.Int64, 1, 0, 1, -1)
        ];
        if (update) inputs = [.. inputs, Matrix(FxElementType.Float32, 10, 20, 30, 40)];
        var call = new FxAtenCall(schema.Name, "", [.. Enumerable.Range(0, inputs.Length)],
            update ? new() : new(new AtenNumber("fill", -7)));
        var expected = update ? Matrix(FxElementType.Float32, 1, 42, 3, 44)
            : Matrix(FxElementType.Float32, 4, -7, 4, 2);
        return new(inputs, new(0, inputs.Length, [new(FxOp.Aten, 0, Call: call)], [inputs.Length]), expected);
    }

    private static Case CoordinateSample(LibrarySchema schema)
    {
        static FxTensor Matrix(FxElementType type, params double[] values) =>
            Tensor(type, values) with { Shape = [2, 2] };
        bool updates = AtenOperations.Kind(schema) == OperationKind.ScatterND;
        bool accumulate = updates && schema.Overload.Contains("hacked_twin", StringComparison.Ordinal);
        FxTensor[] inputs =
        [
            Matrix(FxElementType.Float32, 1, 2, 3, 4),
            Matrix(FxElementType.Int64, -1, -2, 1, 0),
            Matrix(FxElementType.Int64, 1, 0, 0, -1)
        ];
        if (updates) inputs = [.. inputs, Matrix(FxElementType.Float32, 10, 20, 30, 40)];
        int n = inputs.Length;
        var slots = Enumerable.Range(0, n).ToList();
        var steps = new List<FxStep>();
        if (schema.WritesState)
        {
            steps.Add(new(FxOp.Aten, 0, Call: new("clone", "", [0], new())));
            if (schema.Inputs[^1].Out) slots.Add(n);
            else slots[0] = n;
        }
        var arguments = updates ? new AtenArguments(new AtenFlag("accumulate", accumulate)) : new();
        steps.Add(new(FxOp.Aten, slots[0], Call: new(schema.Name, schema.Overload, [.. slots], arguments)));
        int last = n + steps.Count - 1;
        if (schema.WritesState)
        {
            steps.Add(new(FxOp.Aten, last, Call: new("clone", "", [last], new())));
            ++last;
        }
        var expected = updates
            ? accumulate ? Matrix(FxElementType.Float32, 21, 42, 33, 14)
                         : Matrix(FxElementType.Float32, 20, 40, 30, 10)
            : Matrix(FxElementType.Float32, 4, 1, 3, 2);
        return new(inputs, new(0, n, steps, [last]), expected);
    }
}
