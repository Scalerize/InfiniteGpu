using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static AtenBinding BindWrappedProduct(LibrarySchema pack, AtenArguments packing, LibrarySchema product,
        AtenArguments settings, TensorSpec[] inputs)
    {
        if (pack.Name != "_wrapped_linear_prepack" || product.Name != "_wrapped_quantized_linear_prepacked" ||
            !ReferenceEquals(pack, Resolve(pack.Name, "")) || !ReferenceEquals(product, Resolve(product.Name, "")) ||
            inputs.Length != 9 || inputs[3].Dimensions is not [var channels, _]) throw Unsupported();
        packing.Validate(pack);
        settings.Validate(product);
        if (settings.Integer("out_channel") != channels) throw Invalid();
        var op = new MatrixRoutine(MatrixFunction.WrappedInt8);
        return new(op, [0, 1, 2, 3, 4, 5, 6, 7, 8], [], RegionShapes.Infer(op, inputs));
    }

    public const string WeightQuantization = "fbgemm_linear_quantize_weight";

    public static bool IsByteCell(string name) =>
        name is "quantized_rnn_relu_cell" or "quantized_rnn_tanh_cell" or "quantized_gru_cell" or "quantized_lstm_cell";

    public static bool IsByteLinear(LibrarySchema schema) =>
        schema.Name is "fbgemm_linear_int8_weight" or "fbgemm_linear_int8_weight_fp32_activation";

    public static AtenBinding BindByteProduct(LibrarySchema pack, AtenArguments packing, LibrarySchema product,
        AtenArguments arguments, TensorSpec[] inputs)
    {
        if (pack.Name != "fbgemm_pack_quantized_matrix" || pack.Overload is not ("" or "KN") ||
            !ReferenceEquals(pack, Resolve(pack.Name, pack.Overload)) ||
            !IsByteLinear(product) || !ReferenceEquals(product, Resolve(product.Name, "")) ||
            inputs.Length != 4 || inputs[1].Dimensions is not [var n, var k]) throw Unsupported();
        packing.Validate(pack);
        arguments.Validate(product);
        if (pack.Overload == "KN" && (packing.Integer("K") != k || packing.Integer("N") != n) ||
            arguments.Get("weight_scale") is not AtenNumber { Value: var scale } ||
            !float.IsNormal((float)scale) || scale <= 0 ||
            arguments.Get("weight_zero_point") is not AtenInteger { Value: >= -128 and <= 127 } zero)
            throw Unsupported();
        var op = new MatrixRoutine(MatrixFunction.DynamicInt8);
        return new(op, [0, 1, 2, 3, 4, 5],
            [new(ScalarType.Float32, BitConverter.GetBytes((float)scale)),
             new(ScalarType.Int32, BitConverter.GetBytes((int)zero.Value))],
            RegionShapes.Infer(op, [.. inputs, new(ScalarType.Float32, []), new(ScalarType.Int32, [])]));
    }

    public static bool IsHalfLinear(LibrarySchema schema) =>
        schema.Name is "fbgemm_linear_fp16_weight" or "fbgemm_linear_fp16_weight_fp32_activation";

    // Unlike ordinary out variants this positional destination lacks the Out
    // flag and the return value lacks its alias declaration. Do not generalize
    // that exception to another operation.
    private static LibrarySchema? HalfEquivalent(LibrarySchema mutation)
    {
        if (mutation.Overload != "out" || !mutation.WritesState || mutation.Inputs is not
            [_, _, _, { Name: "output", Type: "Tensor", Position: 3, Nullable: false,
                Alias: { Write: true, Before: ["a"], After: ["a"] } }] ||
            !ReferenceEquals(Resolve(mutation.Name, mutation.Overload), mutation) ||
            Resolve(mutation.Name, "") is not { WritesState: false } pure ||
            !mutation.Inputs.AsSpan(0, 3).SequenceEqual(pure.Inputs) ||
            !mutation.Outputs.AsSpan().SequenceEqual(pure.Outputs) ||
            mutation.Attributes.Length != 0 || pure.Attributes.Length != 0) return null;
        return pure;
    }

    public static AtenBinding BindHalfProduct(LibrarySchema schema, TensorSpec[] inputs)
    {
        if (!IsHalfLinear(schema) || !ReferenceEquals(schema, Resolve(schema.Name, "")) ||
            inputs.Length != 3 && (inputs.Length != 2 || !schema.Inputs[^1].Nullable)) throw Unsupported();
        var op = new MatrixRoutine(MatrixFunction.WeightFp16);
        return new(op, [.. Enumerable.Range(0, inputs.Length)], [], RegionShapes.Infer(op, inputs));
    }

    public static AtenBinding BindDynamicProduct(LibrarySchema pack, AtenArguments packing,
        LibrarySchema product, AtenArguments arguments, TensorSpec[] inputs)
    {
        if (!ReferenceEquals(pack, Resolve("_dyn_quant_pack_4bit_weight", "")) ||
            !ReferenceEquals(product, Resolve("_dyn_quant_matmul_4bit", ""))) throw Unsupported();
        packing.Validate(pack);
        arguments.Validate(product);
        long group = arguments.Integer("block_size");
        long columns = arguments.Integer("in_features");
        long channels = arguments.Integer("out_features");
        if (packing.Integer("block_size") != group || packing.Integer("in_features") != columns ||
            packing.Integer("out_features") != channels || group is < 1 or > int.MaxValue ||
            inputs.Length is not (3 or 4) || inputs[0].Dimensions is not [_, var k] || k != columns ||
            inputs[1].Dimensions is not [var n, _] || n != channels) throw Unsupported();
        var op = new MatrixRoutine(MatrixFunction.DynamicInt4) { Split = (int)group };
        return new(op, [.. Enumerable.Range(0, inputs.Length)], [], RegionShapes.Infer(op, inputs));
    }

    private static AtenBinding Trilinear(IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        if (inputs.Count != 3 || inputs.Any(x => x.Type != ScalarType.Float32)) throw Invalid();
        long[][] expansions = [args.Axes("expand1"), args.Axes("expand2"), args.Axes("expand3")];
        int rank = inputs[0].Dimensions.Length + expansions[0].Length;
        long unroll = args.Integer("unroll_dim", 1);
        if (rank is < 1 or > 32 || unroll < 0 || unroll >= rank)
            throw Invalid();
        const string letters = "abcdefghijklmnopqrstuvwxyzABCDEF";
        long[] reduction = args.Axes("sumdim");
        if (reduction.Distinct().Count() != reduction.Length || reduction.Any(d => d < 0 || d >= rank)) throw Invalid();
        var terms = new string[3];
        var lengths = new long[rank];
        for (int i = 0; i < 3; ++i)
        {
            long[] expanded = expansions[i];
            if (inputs[i].Dimensions.Length + expanded.Length != rank || expanded.Distinct().Count() != expanded.Length ||
                expanded.Any(d => d < 0 || d >= rank)) throw Invalid();
            int position = 0;
            terms[i] = "";
            for (int axis = 0; axis < rank; ++axis)
            {
                if (expanded.Contains(axis)) continue;
                long size = inputs[i].Dimensions[position++];
                if (lengths[axis] != 0 && size != lengths[axis]) throw Unsupported();
                lengths[axis] = size;
                terms[i] += letters[axis];
            }
        }
        if (lengths.Contains(0)) throw Unsupported();
        string output = new(Enumerable.Range(0, rank).Where(d => !reduction.Contains(d)).Select(d => letters[d]).ToArray());
        var operation = new EinsteinSum(string.Join(',', terms) + "->" + output);
        return new(operation, [0, 1, 2], [], RegionShapes.Infer(operation, [.. inputs]));
    }

    // Keep only logical [N,K/2] codes and the verified FP32 product. The device's
    // opaque block order has no public port and is never inferred from its bytes.
    public static AtenBinding BindStaticNibbleProduct(LibrarySchema pack, AtenArguments conversion,
        LibrarySchema product, AtenArguments multiplication, TensorSpec[] inputs)
    {
        if (!ReferenceEquals(pack, Resolve("_convert_weight_to_int4pack", "")) ||
            !ReferenceEquals(product, Resolve("_weight_int4pack_mm", ""))) throw Unsupported();
        conversion.Validate(pack);
        multiplication.Validate(product);
        long tiles = conversion.Integer("innerKTiles"), group = multiplication.Integer("qGroupSize");
        if (inputs.Length != 3 || inputs[1].Type != ScalarType.UInt8 || tiles is not (2 or 4 or 8) ||
            inputs[1].Dimensions is not [_, var pairs] || pairs % (8 * tiles) != 0 ||
            group is not (32 or 64 or 128 or 256)) throw Unsupported();
        var productOp = new MatrixRoutine(MatrixFunction.WeightInt4) { Split = (int)group };
        return new(productOp, [0, 1, 2], [], RegionShapes.Infer(productOp, inputs));
    }

    public static ScalarType? ImmediateWidening(string? name) => name switch
    {
        "chalf" => ScalarType.Complex64,
        "_cast_Byte" or "_cast_Char" or "_cast_Short" or "_cast_Half" or "_autocast_to_reduced_precision" => ScalarType.Float32,
        _ => null
    };

    public static bool NeedsPrivateTypedCopy(string? name) =>
        name is "_conj" or "imag" or "view_as_complex" or "view_as_real" or "_ncf_view" or "_ncf_unsqueeze" ||
        ImmediateWidening(name).HasValue;

    private static AtenBinding BindMatrix(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int output)
    {
        string name = schema.Name;
        if (name == "choose_qparams_optimized")
        {
            if (inputs.Count != 1 || (uint)output > 1) throw Unsupported();
            var search = new QuantizationSearch(checked((int)args.Integer("numel")), checked((int)args.Integer("n_bins")),
                args.Number("ratio", 0), checked((int)args.Integer("bit_width")), output == 1);
            return new(search, [0], [], RegionShapes.Infer(search, [inputs[0]]));
        }
        if (name == "nuclear_norm")
        {
            long[] axes = schema.Overload == "dim" ? args.Axes("dim") : [-2L, -1L];
            if (axes.Length != 2 || inputs.Count != 1 || output != 0) throw Invalid();
            var reduction = new NuclearNorm(axes[0], axes[1], args.Flag("keepdim"));
            return new(reduction, [0], [], RegionShapes.Infer(reduction, [inputs[0]]));
        }
        bool Flag(string key, bool fallback) => args.Get(key) is AtenFlag flag ? flag.Value : fallback;
        double? Tolerance(string key) => args.Get(key) is null or AtenNone ? null : args.Number(key, 0);
        bool upper = args.Get("UPLO") switch
        {
            null => Flag("upper", name == "triangular_solve"),
            AtenText { Value: "L" or "l" } => false,
            AtenText { Value: "U" or "u" } => true,
            _ => throw Invalid()
        };
        if (!Flag("compute_uv", true) || !Flag("compute_v", true) || !Flag("pivot", true) ||
            !Flag("unpack_data", true) || !Flag("unpack_pivots", true) ||
            (name == "linalg_lstsq" ? args.Get("driver") is not AtenText { Value: "gelsd" or "gelss" } :
                args.Get("driver") is not (null or AtenNone)) || args.Get("dims") is not (null or AtenNone) ||
            args.Get("mode") is AtenText { Value: not ("reduced" or "complete") }) throw Unsupported();

        var function = name switch
        {
            "_compute_linear_combination" => MatrixFunction.LinearCombination,
            "_int_mm" => MatrixFunction.IntegerProduct,
            "_weight_int8pack_mm" => MatrixFunction.WeightInt8,
            "_convert_weight_to_int4pack_for_cpu" => MatrixFunction.PackInt4,
            "_weight_int4pack_mm_for_cpu" => MatrixFunction.WeightInt4,
            "cholesky" or "linalg_cholesky" or "linalg_cholesky_ex" => MatrixFunction.Cholesky,
            "cholesky_inverse" => MatrixFunction.CholeskyInverse,
            "_cholesky_solve_helper" or "cholesky_solve" => MatrixFunction.CholeskySolve,
            "triangular_solve" or "linalg_solve_triangular" => MatrixFunction.TriangularSolve,
            "inverse" or "linalg_inv" or "linalg_inv_ex" => MatrixFunction.Inverse,
            "linalg_solve" or "linalg_solve_ex" or "_linalg_solve_ex" => MatrixFunction.Solve,
            "_lu_with_info" or "linalg_lu_factor" or "linalg_lu_factor_ex" => MatrixFunction.LuFactor,
            "linalg_lu" => MatrixFunction.Lu,
            "lu_unpack" => MatrixFunction.LuUnpack,
            "lu_solve" or "linalg_lu_solve" => MatrixFunction.LuSolve,
            "_linalg_det" => MatrixFunction.Determinant,
            "linalg_slogdet" or "_linalg_slogdet" or "slogdet" => MatrixFunction.LogDeterminant,
            "logdet" => MatrixFunction.RealLogDeterminant,
            "_cast_Byte" => MatrixFunction.RoundByte,
            "_cast_Char" => MatrixFunction.RoundSignedByte,
            "_cast_Short" => MatrixFunction.RoundShort,
            "_cast_Half" => MatrixFunction.RoundHalf,
            "_autocast_to_reduced_precision" when args.Flag("cpu_enabled") && !args.Flag("cuda_enabled") &&
                args.Get("cpu_dtype") is AtenType { Value: ScalarType.Float16 } &&
                args.Get("cuda_dtype") is AtenType { Value: ScalarType.Float16 } => MatrixFunction.RoundHalf,
            "_cast_Int" => MatrixFunction.TruncateToInt32,
            "chalf" => MatrixFunction.RoundComplexHalf,
            "_conj" or "_conj_copy" => MatrixFunction.Conjugate,
            "angle" => MatrixFunction.PhaseAngle,
            "complex" => MatrixFunction.JoinComplex,
            "polar" => MatrixFunction.Polar,
            "imag" => MatrixFunction.ImaginaryPart,
            "isreal" => MatrixFunction.IsReal,
            "view_as_complex" or "view_as_complex_copy" => MatrixFunction.AsComplex,
            "view_as_real" or "view_as_real_copy" => MatrixFunction.AsPair,
            "matrix_exp" or "linalg_matrix_exp" => MatrixFunction.MatrixExp,
            "matrix_exp_backward" => MatrixFunction.MatrixExpGradient,
            "linalg_tensorinv" => MatrixFunction.TensorInverse,
            "linalg_tensorsolve" => MatrixFunction.TensorSolve,
            "qr" or "linalg_qr" => MatrixFunction.Qr,
            "geqrf" => MatrixFunction.PackedQr,
            "orgqr" or "linalg_householder_product" => MatrixFunction.HouseholderProduct,
            "ormqr" => MatrixFunction.ApplyHouseholder,
            "linalg_eigh" or "_linalg_eigh" or "linalg_eigvalsh" => MatrixFunction.SymmetricEigen,
            "linalg_svdvals" => MatrixFunction.SingularValues,
            "_linalg_svd" or "linalg_svd" or "svd" => MatrixFunction.Svd,
            "linalg_matrix_rank" => MatrixFunction.Rank,
            "linalg_pinv" or "pinverse" => MatrixFunction.PseudoInverse,
            "linalg_cond" => MatrixFunction.Condition,
            "linalg_ldl_factor" or "linalg_ldl_factor_ex" => MatrixFunction.LdlFactor,
            "linalg_ldl_solve" => MatrixFunction.LdlSolve,
            "linalg_eig" or "linalg_eigvals" or "_linalg_eigvals" => MatrixFunction.Eigen,
            "linalg_lstsq" => MatrixFunction.LeastSquares,
            _ => throw Unsupported()
        };

        bool scalarPair = schema.Overload == "atol_rtol_tensor";
        if (scalarPair && inputs.Count == 2) throw Unsupported(); // A missing nullable slot has no position on this wire.
        double norm = args.Get("p") switch
        {
            AtenText { Value: "fro" } => 0,
            AtenText => throw Unsupported(),
            _ => args.Number("p", 2)
        };
        if (norm == 0 && args.Get("p") is not AtenText) throw Invalid();
        var op = new MatrixRoutine(function,
            name == "_linalg_solve_ex" ? output switch { 1 => 2, 2 => 3, 3 => 1, _ => 0 } : output)
        {
            Upper = upper,
            Right = !Flag("left", true),
            Transpose = args.Flag("transpose") || args.Flag("adjoint") || name == "svd",
            UnitDiagonal = args.Flag("unitriangular"),
            Hermitian = args.Flag("hermitian"),
            CheckErrors = Flag("check_errors", !name.EndsWith("_ex", StringComparison.Ordinal) &&
                name is not ("_linalg_det" or "_linalg_slogdet" or "linalg_slogdet" or "logdet" or "slogdet")),
            Full = args.Get("mode") is AtenText { Value: "complete" } || !Flag("some", true) ||
                Flag("full_matrices", name == "linalg_svd"),
            Split = checked((int)(function switch
            {
                MatrixFunction.PackInt4 => args.Integer("innerKTiles"),
                MatrixFunction.WeightInt4 => args.Integer("qGroupSize"),
                _ => args.Integer("ind", 2)
            })),
            Norm = norm,
            AbsoluteTolerance = Tolerance("tol") ?? Tolerance("atol"),
            RelativeTolerance = Tolerance("rcond") ?? Tolerance("rtol") ?? (name == "pinverse" ? 1e-15 : null),
            AbsoluteInput = schema.Overload == "tol_tensor" || scalarPair && inputs.Count == 3,
            RelativeInput = schema.Overload == "rcond_tensor" || scalarPair && inputs.Count == 3
        };
        int[] operands = name switch
        {
            "cholesky_solve" or "_cholesky_solve_helper" or "triangular_solve" => [1, 0],
            "lu_solve" => [1, 2, 0],
            _ => [.. Enumerable.Range(0, inputs.Count)]
        };
        if (operands.Length != inputs.Count) throw Invalid();
        return new(op, operands, [], RegionShapes.Infer(op, [.. operands.Select(i => inputs[i])]));
    }
}
