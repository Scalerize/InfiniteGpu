using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static AtenBinding Scatter(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        if (args.Get("include_self") is AtenFlag { Value: false } || args.Number("alpha", 1) != 1)
            throw Unsupported();
        bool axisVector = schema.Name.StartsWith("index_", StringComparison.Ordinal);
        bool scalar = schema.Name == "index_fill" || schema.Overload is "value" or "value_reduce";
        string? reduction = (args.Get("reduce") as AtenText)?.Value;
        var combine = (schema.Name, reduction) switch
        {
            ("index_copy" or "index_fill" or "scatter", null) => ScatterReduction.None,
            ("index_add" or "scatter_add", null) or ("scatter", "add") or ("scatter_reduce", "sum") =>
                ScatterReduction.Add,
            ("scatter", "multiply") or ("index_reduce" or "scatter_reduce", "prod") => ScatterReduction.Mul,
            _ => throw Unsupported()
        };
        var operation = new IndexedOperation(OperationKind.ScatterElements, axis: args.Integer("dim"),
            reduction: combine, axisVector: axisVector, scalarUpdate: scalar, allowNegative: schema.Name == "index_fill");
        // index_fill permits a scalar tensor. A literal is encoded once and expanded by the backend.
        AtenLiteral[] constants = inputs.Count == 2
            ? [new(ScalarType.Float32, BitConverter.GetBytes(FloatLiteral(args.Get("value"))))]
            : [];
        TensorSpec value = inputs.Count == 2 ? new(ScalarType.Float32, []) : inputs[2];
        var result = RegionShapes.Infer(operation, [inputs[0], inputs[1], value]);
        return new(operation, [0, 1, 2], constants, result);
    }
}
