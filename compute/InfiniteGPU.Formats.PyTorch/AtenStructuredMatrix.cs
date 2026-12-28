using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsStructuredTile(string name) => name is "_sparse_semi_structured_tile" or
        "_sparse_semi_structured_apply" or "_sparse_semi_structured_apply_dense";

    private static AtenBinding StructuredTile(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments attributes, int output)
    {
        var function = schema.Name switch
        {
            "_sparse_semi_structured_tile" when attributes.Get("use_cutlass") is null or AtenFlag { Value: true }
                => attributes.Get("algorithm") switch
                {
                    null or AtenText { Value: "" or "largest_values_greedy" } => MatrixFunction.SparseTile,
                    AtenText { Value: "largest_abs_values_greedy" } => MatrixFunction.SparseAbsTile,
                    _ => throw Unsupported()
                },
            "_sparse_semi_structured_apply" => MatrixFunction.ApplyTile,
            "_sparse_semi_structured_apply_dense" => MatrixFunction.ApplyTileDense,
            _ => throw Unsupported()
        };
        var operation = new MatrixRoutine(function, output);
        return new(operation, Enumerable.Range(0, inputs.Count).ToArray(), [], RegionShapes.Infer(operation, [.. inputs]));
    }

    public static bool IsStructuredMatrix(string name) => name is "_to_sparse_semi_structured" or
        "_sparse_semi_structured_mm" or "_sparse_semi_structured_addmm" or "_sparse_semi_structured_linear" or
        "_cslt_compress" or "_cslt_sparse_mm";

    private static AtenBinding StructuredMatrix(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments attributes, int output)
    {
        if (schema.Name != "_to_sparse_semi_structured" &&
            attributes.Get("out_dtype") is not AtenType { Value: ScalarType.Int32 }) throw Unsupported();
        (MatrixFunction function, int[] order) = schema.Name switch
        {
            "_to_sparse_semi_structured" => (MatrixFunction.PackStructured, new[] { 0 }),
            "_sparse_semi_structured_mm" => (MatrixFunction.StructuredProduct, new[] { 0, 1, 2 }),
            "_sparse_semi_structured_addmm" when attributes.Number("alpha", 1) == 1 && attributes.Number("beta", 1) == 1
                => (MatrixFunction.StructuredProduct, new[] { 1, 2, 3, 0 }),
            "_sparse_semi_structured_linear" when attributes.Get("activation") is null or AtenNone or AtenText { Value: "none" }
                => (MatrixFunction.StructuredLinear, inputs.Count == 3 ? new[] { 1, 2, 0 } : new[] { 1, 2, 0, 3 }),
            _ => throw Unsupported()
        };
        var op = new MatrixRoutine(function, output);
        return new(op, order, [], RegionShapes.Infer(op, [.. order.Select(i => inputs[i])]));
    }

    // Explicit, local provider query. Do not register as an unconditional
    // operation: an algorithm ID is meaningful only on the measured backend.
    public static CuSparseLtSelection? SearchStructuredPair(LibrarySchema producer, LibrarySchema search,
        AtenArguments attributes, IRegionBackend backend, ExecutionPolicy policy, Runtime.TensorRegion pair,
        ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right, CancellationToken token)
    {
        if (!ReferenceEquals(producer, Resolve("_cslt_compress", "")) ||
            !ReferenceEquals(search, Resolve("_cslt_sparse_mm_search", ""))) throw Unsupported();
        attributes.Validate(search);
        if (attributes.Get("out_dtype") is not AtenType { Value: ScalarType.Int32 } ||
            attributes.Flag("transpose_result")) throw Unsupported();
        return CuSparseLtSearch.Select(backend, policy, pair, left, right, token);
    }

    public static AtenBinding BindStructuredPair(LibrarySchema producer, LibrarySchema consumer,
        AtenArguments attributes, TensorSpec[] logical)
    {
        if (!ReferenceEquals(producer, Resolve("_cslt_compress", "")) ||
            !ReferenceEquals(consumer, Resolve("_cslt_sparse_mm", ""))) throw Unsupported();
        attributes.Validate(consumer);
        if (logical.Length != 2 || attributes.Get("out_dtype") is not AtenType { Value: ScalarType.Int32 } ||
            attributes.Flag("transpose_result") || attributes.Integer("alg_id") != 0 ||
            attributes.Integer("split_k", 1) != 1 || attributes.Integer("split_k_mode", -1) != -1) throw Unsupported();
        var op = new MatrixRoutine(MatrixFunction.PairedStructuredProduct);
        return new(op, [0, 1], [], RegionShapes.Infer(op, logical));
    }
}
