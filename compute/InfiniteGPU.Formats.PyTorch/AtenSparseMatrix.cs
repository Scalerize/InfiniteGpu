using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static SparseStorage? MatrixStorage(AtenArguments arguments) =>
        arguments.Get("layout") switch
        {
            null or AtenNone => (SparseStorage?)null,
            AtenText { Value: "sparse_coo" } => SparseStorage.Coo,
            AtenText { Value: "sparse_csr" } => SparseStorage.Csr,
            AtenText { Value: "sparse_csc" } => SparseStorage.Csc,
            AtenText { Value: "sparse_bsr" } => SparseStorage.Bsr,
            AtenText { Value: "sparse_bsc" } => SparseStorage.Bsc,
            _ => throw Unsupported()
        };

    public static bool IsEmptyCoo(LibrarySchema schema) =>
        schema is { Name: "sparse_coo_tensor", Overload: "size" } or
                  { Name: "_sparse_coo_tensor_with_dims", Overload: "" };

    public static bool IsCooDestination(LibrarySchema schema) =>
        schema is { Name: "sparse_coo_tensor", Overload: "size_out" } or
                  { Name: "_sparse_coo_tensor_with_dims" or "_sparse_coo_tensor_with_dims_and_tensors", Overload: "out" };

    private static LibrarySchema? CooEquivalent(LibrarySchema mutation)
    {
        string overload = mutation.Name == "sparse_coo_tensor" ? "size" : "";
        if (!ReferenceEquals(mutation, Resolve(mutation.Name, mutation.Overload)) ||
            mutation is not { WritesState: true, Inputs: [.., { Name: "out", Out: true, Alias.Write: true }],
                Outputs: [{ Alias.Write: true }] } ||
            Resolve(mutation.Name, overload) is not { WritesState: false } pure ||
            !pure.Inputs.AsSpan().SequenceEqual(mutation.Inputs.AsSpan()[..^1]) ||
            !pure.Attributes.Where(a => a.Name is not ("layout" or "device" or "dtype" or "pin_memory"))
                .Select(a => a.Name == "is_coalesced" ? a with { Position = a.Position - 4 } : a)
                .SequenceEqual(mutation.Attributes)) return null;
        return pure;
    }

    public static bool IsSparseConstructor(LibrarySchema schema) => schema.Name is
        "_sparse_coo_tensor_with_dims" or
        "_gather_sparse_backward" or "embedding_sparse_backward" or "_embedding_bag_sparse_backward" or
        "to_sparse" or "_to_sparse" or "to_sparse_csr" or "_to_sparse_csr" or "to_sparse_csc" or "_to_sparse_csc" or
        "to_sparse_bsr" or "_to_sparse_bsr" or "to_sparse_bsc" or "_to_sparse_bsc" or
        "_spdiags" or "sparse_coo_tensor" or "_sparse_coo_tensor_unsafe" or "_sparse_coo_tensor_with_dims_and_tensors" or
        "sparse_csr_tensor" or "sparse_csc_tensor" or "sparse_bsr_tensor" or "sparse_bsc_tensor" or
        "_sparse_csr_tensor_unsafe" or "_sparse_csc_tensor_unsafe" or "_sparse_bsr_tensor_unsafe" or
        "_sparse_bsc_tensor_unsafe" or "sparse_compressed_tensor" or "_sparse_compressed_tensor_unsafe";

    public static bool IsSparseMutation(LibrarySchema schema) => schema.Name is "_coalesced_" or
        "sparse_resize_" or "sparse_resize_and_clear_" or "copy_sparse_to_sparse_" or "resize_as_sparse_";

    public static int SparseInputs(LibrarySchema schema) => schema.Name switch
    {
        "_sparse_softmax_backward_data" or "_sparse_log_softmax_backward_data" => 3,
        "_sparse_sparse_matmul" or "_sparse_mask_projection" or "sspaddmm" or "copy_sparse_to_sparse" or
            "resize_as_sparse" or "copy_sparse_to_sparse_" or "resize_as_sparse_" => 2,
        _ => IsSparseConstructor(schema) ? 0 : 1
    };

    public static bool IsSparseTransform(LibrarySchema schema) => IsSparseMutation(schema) ||
        SparseInputs(schema) > 1 || schema.Name is "coalesce" or "_coalesce" or
        "_coalesced" or "_sparse_softmax" or "_sparse_log_softmax" or "_sparse_broadcast_to" or "_sparse_broadcast_to_copy" or
        "sparse_mask" or "to_dense_backward" or "_sparse_sum_backward" or "sparse_sampled_addmm" or
        "_sparse_csr_sum" or "_sparse_csr_prod" or "hspmm" or "smm" or "sparse_resize" or "sparse_resize_and_clear";

    public static bool IsStoredComponent(LibrarySchema schema) => schema.Overload is "" or "out" && schema.Name is
        "_indices" or "_indices_copy" or "indices" or "indices_copy" or "_values" or "_values_copy" or "values" or
        "values_copy" or "crow_indices" or "crow_indices_copy" or "ccol_indices" or "ccol_indices_copy" or
        "row_indices" or "row_indices_copy" or "col_indices" or "col_indices_copy";

    public static bool IsComponentView(LibrarySchema schema) =>
        IsStoredComponent(schema) && !schema.Name.EndsWith("_copy", StringComparison.Ordinal);

    public static bool IsSparseConsumer(LibrarySchema schema) =>
        IsSparseTransform(schema) || IsStoredComponent(schema) || schema.Name is
        "_sparse_mm_reduce_impl" or "_sparse_mm_reduce_impl_backward" or
        "to_dense" or "_to_dense" or "_sparse_sum" or "_sparse_mm" or "_sparse_addmm" or "native_norm" or "_spsolve";

    // These kernels allocate an independent sparse result for the input
    // layouts accepted here. Aliasing views and borrowed indices are excluded.
    public static bool OwnsSparseResult(LibrarySchema schema) =>
        IsCooDestination(schema) || IsEmptyCoo(schema) || SparseInputs(schema) > 1 || schema.Name is
        "_to_sparse" or "_to_sparse_csr" or "_to_sparse_csc" or "_to_sparse_bsr" or "_to_sparse_bsc" or
        "_spdiags" or "_coalesce" or "_coalesced" or "_sparse_broadcast_to_copy" or
        "_sparse_softmax" or "_sparse_log_softmax" or "sparse_mask" or "_sparse_sum_backward" or
        "sparse_sampled_addmm" or "_sparse_csr_sum" or "_sparse_csr_prod" or "hspmm" or
        "sparse_resize" or "sparse_resize_and_clear";

    public static bool InfersSparseSize(LibrarySchema schema) => IsSparseConstructor(schema) &&
        schema.Overload is "indices" or "crow_col_value" or "ccol_row_value" or "comp_plain_value";

    public static AtenBinding SparseConstructor(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments, ReadOnlyMemory<byte>[]? data = null, CancellationToken token = default)
    {
        if (Kind(schema) != OperationKind.LinearAlgebra || !IsSparseConstructor(schema) ||
            schema.WritesState || inputs.Count != schema.Inputs.Length &&
            !(schema.Name == "_embedding_bag_sparse_backward" && inputs.Count == 5 &&
                schema.Inputs is [_, _, _, _, _, { Name: "per_sample_weights", Nullable: true }])) throw Unsupported();
        arguments.Validate(schema);
        if (schema.Name is "_gather_sparse_backward" or "embedding_sparse_backward" or "_embedding_bag_sparse_backward")
        {
            if (inputs[0].Dimensions is not [var initialRows, var initialColumns] ||
                arguments.Flag("scale_grad_by_freq") || arguments.Integer("padding_idx", -1) != -1) throw Unsupported();
            var function = schema.Name switch
            {
                "_gather_sparse_backward" when arguments.Integer("dim") is 0 or -2 => SparseAction.GatherRows,
                "_gather_sparse_backward" when arguments.Integer("dim") is 1 or -1 => SparseAction.GatherColumns,
                "embedding_sparse_backward" => SparseAction.EmbeddingGrad,
                "_embedding_bag_sparse_backward" when inputs.Count == 5 && arguments.Integer("mode") == 1 => SparseAction.BagGrad,
                _ => throw Unsupported()
            };
            int size = checked((int)arguments.Integer("num_weights", initialRows));
            var gradient = new SparseMatrix(SparseStorage.Coo, function, size, checked((int)initialColumns));
            return new(gradient, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(gradient, [.. inputs]));
        }
        if (arguments.Flag("pin_memory") || arguments.Get("device") is not (null or AtenNone) ||
            arguments.Get("dtype") is not (null or AtenNone or AtenType { Value: ScalarType.Float32 }) ||
            schema.Name is "_sparse_coo_tensor_with_dims" or "_sparse_coo_tensor_with_dims_and_tensors" &&
                (arguments.Integer("sparse_dim") != 2 || arguments.Integer("dense_dim") != 0)) throw Unsupported();

        var layout = MatrixStorage(arguments);
        if (IsEmptyCoo(schema))
        {
            if (layout is not (null or SparseStorage.Coo) ||
                arguments.Get("size") is not AtenIntegers { Values: [var rowCount, var columnCount] })
                throw Unsupported();
            // Same immutable scalar convention as dense ATen factories.
            var empty = new SparseMatrix(SparseStorage.Coo, SparseAction.EmptyCoo, checked((int)rowCount),
                checked((int)columnCount));
            return new(empty, [0], [new(ScalarType.Float32, new byte[sizeof(float)])],
                RegionShapes.Infer(empty, [new(ScalarType.Float32, [])]));
        }
        if (schema.Name == "_spdiags")
        {
            if (layout is not (null or SparseStorage.Coo) ||
                arguments.Get("shape") is not AtenIntegers { Values: [var height, var width] }) throw Unsupported();
            var diagonals = new SparseMatrix(SparseStorage.Coo, SparseAction.Diagonals,
                checked((int)height), checked((int)width));
            return new(diagonals, [0, 1], [], RegionShapes.Infer(diagonals, [.. inputs]));
        }
        var storage = schema.Name switch
        {
            "to_sparse" or "_to_sparse" => layout ?? SparseStorage.Coo,
            "to_sparse_csr" or "_to_sparse_csr" => SparseStorage.Csr,
            "to_sparse_csc" or "_to_sparse_csc" => SparseStorage.Csc,
            "to_sparse_bsr" or "_to_sparse_bsr" => SparseStorage.Bsr,
            "to_sparse_bsc" or "_to_sparse_bsc" => SparseStorage.Bsc,
            "sparse_coo_tensor" or "_sparse_coo_tensor_unsafe" or "_sparse_coo_tensor_with_dims_and_tensors" => SparseStorage.Coo,
            "sparse_csr_tensor" or "_sparse_csr_tensor_unsafe" => SparseStorage.Csr,
            "sparse_csc_tensor" or "_sparse_csc_tensor_unsafe" => SparseStorage.Csc,
            "sparse_bsr_tensor" or "_sparse_bsr_tensor_unsafe" => SparseStorage.Bsr,
            "sparse_bsc_tensor" or "_sparse_bsc_tensor_unsafe" => SparseStorage.Bsc,
            "sparse_compressed_tensor" or "_sparse_compressed_tensor_unsafe"
                when layout is { } compressed && compressed != SparseStorage.Coo => compressed,
            _ => throw Unsupported()
        };
        if (layout != null && layout != storage) throw Invalid();
        if (inputs.Count == 1)
        {
            if (inputs[0].Dimensions is not [var height, var width] || arguments.Integer("dense_dim") != 0 ||
                arguments.Integer("sparse_dim", 2) != 2) throw Unsupported();
            bool blocks = storage is SparseStorage.Bsr or SparseStorage.Bsc;
            (int blockRows, int blockColumns) = (blocks, arguments.Get("blocksize")) switch
            {
                (true, AtenIntegers { Values: [var bh, var bw] }) => (checked((int)bh), checked((int)bw)),
                (false, null or AtenNone) => (1, 1),
                _ => throw Unsupported()
            };
            var conversion = new SparseMatrix(storage, SparseAction.FromDense, (int)height, (int)width,
                coalesced: storage == SparseStorage.Coo, blockRows: blockRows, blockColumns: blockColumns);
            return new(conversion, [0], [], RegionShapes.Infer(conversion, [.. inputs]));
        }
        bool infer = InfersSparseSize(schema);
        (int rows, int columns) = infer
            ? SparseDimensions.Infer(storage, inputs, data ?? throw Unsupported(), token)
            : arguments.Get("size") is AtenIntegers { Values: [var m, var n] }
                ? (checked((int)m), checked((int)n)) : throw Unsupported();
        var operation = new SparseMatrix(storage, SparseAction.Construct,
            rows, columns, arguments.Flag("is_coalesced"), inferSize: infer);
        return new(operation, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(operation, [.. inputs]));
    }

    /// <summary>A projection can only be bound together with its sparse producer.</summary>
    public static AtenBinding BindSparseConsumer(LibrarySchema schema, SparseMatrix producer,
        IReadOnlyList<TensorSpec> inputs, AtenArguments arguments, int output = 0)
    {
        if (Kind(schema) != OperationKind.LinearAlgebra || schema.WritesState ||
            output != (schema.Name == "_sparse_mm_reduce_impl_backward" ? 1 : 0) ||
            !producer.ProducesRecords || !IsSparseConsumer(schema) ||
            inputs.Count != schema.Inputs.Length) throw Unsupported();
        arguments.Validate(schema);
        if (arguments.Get("dtype") is not (null or AtenNone or AtenType { Value: ScalarType.Float32 }))
            throw Unsupported();
        if (IsSparseTransform(schema))
        {
            if (schema.Name is "sparse_mask" or "to_dense_backward" or "_sparse_sum_backward" or "sparse_sampled_addmm" or
                "_sparse_csr_sum" or "_sparse_csr_prod" or "hspmm" or "smm" or "sparse_resize" or "sparse_resize_and_clear")
                return BindPattern(schema, producer, inputs, arguments);
            return BindCoordinateTransform(schema, producer, inputs[0], arguments);
        }
        if (arguments.Get("dim") is { } axes && axes is not AtenIntegers
            { Values: [0 or -2, 1 or -1] or [1 or -1, 0 or -2] } &&
            !(schema.Name == "native_norm" && axes is AtenIntegers { Values: [] }))
            throw Unsupported();
        var action = (schema.Name, schema.Overload) switch
        {
            ("to_dense" or "_to_dense", "") => SparseAction.Dense,
            ("_indices" or "_indices_copy", "") when producer.Storage == SparseStorage.Coo => SparseAction.StoredCoordinates,
            ("indices" or "indices_copy", "") when producer.Coalesced => SparseAction.StoredCoordinates,
            ("_values" or "_values_copy", "") when producer.Storage == SparseStorage.Coo => SparseAction.StoredValues,
            ("values" or "values_copy", "") when producer.Coalesced ||
                producer.Storage is SparseStorage.Csr or SparseStorage.Csc => SparseAction.StoredValues,
            ("crow_indices" or "crow_indices_copy", "") when producer.Storage == SparseStorage.Csr => SparseAction.StoredOffsets,
            ("ccol_indices" or "ccol_indices_copy", "") when producer.Storage == SparseStorage.Csc => SparseAction.StoredOffsets,
            ("row_indices" or "row_indices_copy", "") when producer.Storage == SparseStorage.Csc => SparseAction.StoredIndices,
            ("col_indices" or "col_indices_copy", "") when producer.Storage == SparseStorage.Csr => SparseAction.StoredIndices,
            ("native_norm", _) when producer.Coalesced && !arguments.Flag("keepdim") &&
                arguments.Get("dtype") is null or AtenNone => arguments.Number("p", 2) switch
            {
                1 => SparseAction.NormOne,
                2 => SparseAction.NormTwo,
                _ => throw Unsupported()
            },
            ("_sparse_sum", _) => SparseAction.Sum,
            ("_sparse_addmm", "") => SparseAction.AddProduct,
            ("_sparse_mm", "") => SparseAction.Product,
            ("_spsolve", "") when producer.Storage == SparseStorage.Csr &&
                arguments.Get("left") is null or AtenFlag { Value: true } => SparseAction.SolveSystem,
            ("_sparse_mm_reduce_impl_backward", "") when producer is
                { Storage: SparseStorage.Csr, Action: SparseAction.Construct } &&
                arguments.Axes("output_mask") is [0, 1] => arguments.Get("reduce") switch
            {
                AtenText { Value: "amax" } => SparseAction.MaximumAdjoint,
                AtenText { Value: "amin" } => SparseAction.MinimumAdjoint,
                _ => throw Unsupported()
            },
            ("_sparse_mm", "reduce") or ("_sparse_mm_reduce_impl", "") when producer.Storage == SparseStorage.Csr =>
                arguments.Get("reduce") switch
            {
                AtenText { Value: "sum" } => SparseAction.Product,
                AtenText { Value: "mean" } => SparseAction.RowMean,
                AtenText { Value: "amax" } => SparseAction.RowMaximum,
                AtenText { Value: "amin" } => SparseAction.RowMinimum,
                _ => throw Unsupported()
            },
            _ => throw Unsupported()
        };
        var operation = new SparseMatrix(producer.Storage, action, producer.Rows, producer.Columns, producer.Coalesced,
            (float)arguments.Number("alpha", 1), (float)arguments.Number("beta", 1));
        if (operation.IsField && !operation.Consumes(producer)) throw Unsupported();
        return new(operation, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(operation, [.. inputs]));
    }

    public static AtenBinding BindSparseGroup(LibrarySchema schema, IReadOnlyList<RegionStep> steps, int last,
        TensorSpec[] inputs, AtenArguments arguments)
    {
        int arity = SparseInputs(schema);
        if (arity is not (2 or 3) || Kind(schema) != OperationKind.LinearAlgebra || schema.WritesState ||
            inputs.Length != schema.Inputs.Length || last < arity - 1 || last >= steps.Count ||
            steps[last - arity + 1].Operation is not SparseMatrix a || steps[last - arity + 2].Operation is not SparseMatrix b)
            throw Unsupported();
        arguments.Validate(schema);
        var action = schema.Name switch
        {
            "_sparse_sparse_matmul" => SparseAction.SparseProduct,
            "sspaddmm" => SparseAction.SparseAddProduct,
            "copy_sparse_to_sparse" when !arguments.Flag("non_blocking") => SparseAction.Copy,
            "resize_as_sparse" => SparseAction.ResizeLike,
            "_sparse_mask_projection" => SparseAction.ProjectMask,
            "_sparse_softmax_backward_data" when arguments.Integer("dim") is 1 or -1 => SparseAction.SoftmaxGradient,
            "_sparse_log_softmax_backward_data" when arguments.Integer("dim") is 1 or -1 => SparseAction.LogSoftmaxGradient,
            _ => throw Unsupported()
        };
        int inner = action == SparseAction.SparseProduct ? a.Columns : action == SparseAction.SparseAddProduct ? b.Columns : 0;
        var op = new SparseMatrix(SparseStorage.Coo, action, action == SparseAction.ResizeLike ? b.Rows : a.Rows,
            action is SparseAction.ResizeLike or SparseAction.SparseProduct ? b.Columns : a.Columns,
            alpha: (float)arguments.Number("alpha", 1), beta: (float)arguments.Number("beta", 1), sourceColumns: inner);
        if (!op.Consumes(a) || !op.Consumes(b, 1) ||
            arity == 3 && (steps[last].Operation is not SparseMatrix c || !op.Consumes(c, 2))) throw Unsupported();
        return new(op, [.. Enumerable.Range(0, inputs.Length)], [], RegionShapes.Infer(op, inputs));
    }

    private static AtenBinding BindPattern(LibrarySchema schema, SparseMatrix source,
        IReadOnlyList<TensorSpec> inputs, AtenArguments arguments)
    {
        SparseAction action;
        int rows = source.Rows, columns = source.Columns, sourceColumns = 0;
        bool ordered = false;
        switch (schema.Name)
        {
            case "_sparse_csr_sum" or "_sparse_csr_prod":
                if (!arguments.Flag("keepdim") || arguments.Get("dim") is not AtenIntegers { Values: [1 or -1] })
                    throw Unsupported();
                sourceColumns = columns;
                columns = 1;
                action = schema.Name == "_sparse_csr_sum" ? SparseAction.SumRows : SparseAction.ProductRows;
                break;
            case "sparse_sampled_addmm":
                action = SparseAction.SampledProduct;
                break;
            case "sparse_mask" or "to_dense_backward":
                if (arguments.Get("masked_grad") is AtenFlag { Value: false }) throw Unsupported();
                action = SparseAction.Mask;
                ordered = true;
                break;
            case "_sparse_sum_backward":
                if (arguments.Get("dim") is not AtenIntegers { Values: [0 or -2, 1 or -1] or [1 or -1, 0 or -2] })
                    throw Unsupported();
                action = SparseAction.SumBackward;
                ordered = true;
                break;
            case "smm" or "hspmm":
                if (inputs[1].Dimensions is not [_, var features]) throw Invalid();
                sourceColumns = columns;
                columns = checked((int)features);
                action = SparseAction.HybridProduct;
                break;
            case "sparse_resize" or "sparse_resize_and_clear":
                if (arguments.Integer("sparse_dim") != 2 || arguments.Integer("dense_dim") != 0 ||
                    arguments.Get("size") is not AtenIntegers { Values: [var height, var width] }) throw Unsupported();
                rows = checked((int)height);
                columns = checked((int)width);
                action = schema.Name == "sparse_resize" ? SparseAction.Resize : SparseAction.ResizeClear;
                break;
            default: throw Unsupported();
        }
        var op = new SparseMatrix(source.Storage, action, rows, columns, ordered, (float)arguments.Number("alpha", 1),
            (float)arguments.Number("beta", 1), sourceColumns: sourceColumns);
        if (!op.Consumes(source)) throw Unsupported();
        return new(op, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(op, [.. inputs]));
    }

    private static AtenBinding BindCoordinateTransform(LibrarySchema schema, SparseMatrix producer,
        TensorSpec cells, AtenArguments arguments)
    {
        if (producer.Storage != SparseStorage.Coo) throw Unsupported();
        int rows = producer.Rows, columns = producer.Columns;
        bool ordered = true;
        SparseAction action;
        if (schema.Name is "_sparse_broadcast_to" or "_sparse_broadcast_to_copy")
        {
            if (arguments.Get("size") is not AtenIntegers { Values: [var height, var width] } ||
                rows != 1 && height != rows || columns != 1 && width != columns) throw Invalid();
            action = (rows != height, columns != width) switch
            {
                (true, true) => SparseAction.ExpandAll,
                (false, true) => SparseAction.ExpandColumns,
                (true, false) => SparseAction.ExpandRows,
                _ => throw Unsupported()
            };
            ordered = false;
            rows = checked((int)height);
            columns = checked((int)width);
        }
        else if (schema.Name == "_coalesced")
        {
            action = SparseAction.Reflag;
            ordered = arguments.Flag("coalesced");
        }
        else if (schema.Name is "_coalesce" or "coalesce") action = SparseAction.Coalesce;
        else
        {
            if (arguments.Integer("dim") is not (1 or -1) || arguments.Flag("half_to_float"))
                throw Unsupported();
            action = schema.Name == "_sparse_softmax" ? SparseAction.Softmax : SparseAction.LogSoftmax;
        }
        var operation = new SparseMatrix(SparseStorage.Coo, action, rows, columns, ordered);
        return new(operation, [0], [], RegionShapes.Infer(operation, [cells]));
    }
}
