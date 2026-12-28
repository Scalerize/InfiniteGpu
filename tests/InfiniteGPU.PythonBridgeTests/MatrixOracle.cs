using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class MatrixOracle
{
    internal const int Count = 214;
    internal const int Destinations = 92;

    internal static bool ComplexSource(LibrarySchema schema) =>
        schema is { Name: "tensor" or "as_tensor", Overload: "complex" };

    private static bool ComplexPair(LibrarySchema schema) => ComplexSource(schema) ||
        AtenOperations.Kind(schema) == OperationKind.LinearAlgebra && (AtenOperations.NeedsPrivateTypedCopy(schema.Name) ||
            schema.Name is "_cast_Int" or "_conj_copy" or "angle" or "complex" or "polar" or "isreal" or
                "view_as_complex_copy" or "view_as_real_copy");

    private static bool NeedsCopy(LibrarySchema schema) =>
        schema.WritesState || AtenOperations.NeedsPrivateTypedCopy(schema.Name);

    // These kernels need a fused graph (pack + single consumer or sparse
    // projection), and have their own native fixtures. A one-node dense
    // fixture must neither claim them nor count their output writes twice.
    internal static bool RequiresPrivateProgram(LibrarySchema schema) =>
        AtenOperations.IsStructuredMatrix(schema.Name) || AtenOperations.IsScaledProduct(schema.Name) ||
        AtenOperations.IsStructuredTile(schema.Name) ||
        AtenOperations.IsPhysicalWeight(schema.Name) ||
        AtenOperations.IsBlockedLayout(schema.Name) || AtenOperations.IsQuantizedAllocation(schema) ||
        AtenOperations.IsHalfLinear(schema) || AtenOperations.IsByteLinear(schema) || AtenOperations.IsByteCell(schema.Name) ||
        schema.Name is "fbgemm_pack_gemm_matrix_fp16" or "fbgemm_pack_quantized_matrix" or
            "_convert_weight_to_int4pack" or "_weight_int4pack_mm" or
            "_dyn_quant_pack_4bit_weight" or "_dyn_quant_matmul_4bit" or
            "_wrapped_linear_prepack" or "_wrapped_quantized_linear_prepacked" or
            "_sparse_mm_reduce_impl" or "_sparse_mm_reduce_impl_backward";

    internal static bool Includes(LibrarySchema schema) =>
        AtenOperations.IsSparseIndex(schema) || ComplexSource(schema) ||
        !IsLowBit(schema) && !SparseMatrixOracle.Includes(schema) && !RequiresPrivateProgram(schema) &&
            !AtenOperations.IsPackedSequence(schema) &&
            AtenOperations.Kind(schema) is OperationKind.LinearAlgebra or OperationKind.Fourier ||
        schema.Name is "fft_fftfreq" or "fft_rfftfreq" or "_trilinear" or "_grouped_mm";

    internal static int Arity(string name) => name switch
    {
        "_to_sparse_semi_structured" => 2,
        "_linalg_solve_ex" or "_linalg_slogdet" or "linalg_lstsq" => 4,
        "_fused_moving_avg_obs_fq_helper_functional" => 6,
        "_fused_moving_avg_obs_fq_helper" or "choose_qparams_optimized" => 2,
        "_nested_compute_contiguous_strides_offsets" => 2,
        "_fake_quantize_learnable_per_channel_affine_backward" or "_fake_quantize_learnable_per_tensor_affine_backward" => 3,
        "fake_quantize_per_tensor_affine_cachemask" or "fake_quantize_per_channel_affine_cachemask" or
            "_fake_quantize_per_tensor_affine_cachemask_tensor_qparams" => 2,
        "linalg_ldl_factor_ex" => 3,
        "linalg_ldl_factor" or "linalg_eig" => 2,
        "_linalg_det" or "_lu_with_info" or "linalg_lu_factor_ex" or "linalg_lu" or "lu_unpack" or
            "svd" or "_linalg_svd" or "linalg_svd" => 3,
        "_linalg_eigh" or "linalg_eigh" or "linalg_cholesky_ex" or "linalg_inv_ex" or
            "linalg_lu_factor" or "linalg_qr" or "linalg_slogdet" or "slogdet" or "linalg_solve_ex" or
            "geqrf" or "qr" or "triangular_solve" => 2,
        _ => 1
    };

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema) ??
            throw new InvalidDataException("Unsafe matrix destination.") : schema;
        var sample = Example(pure);
        var steps = new List<FxStep>();
        int count = sample.Inputs.Length;
        bool observer = AtenOperations.IsPrivateObserver(schema);
        if (observer)
        {
            sample = sample with { Results = sample.Results[..schema.Outputs.Length] };
            for (int i = 3; i < count; ++i)
                steps.Add(new(FxOp.Aten, i, Call: new("clone", "", [i], new())));
        }
        int ports = sample.Results.Length;
        if (schema.WritesState && SeedWithOperation(pure))
        {
            var seed = new FxStep(FxOp.Aten, 0, Call: new(pure.Name, pure.Overload,
                [.. Enumerable.Range(0, count)], sample.Arguments));
            steps.AddRange(AtenOperations.IsAffineList(pure) ? seed.PartitionResults(ports) : [seed]);
        }
        else if (schema.WritesState && (!observer || schema.Inputs[^1].Out))
        {
            foreach (var output in sample.Results)
            {
                var size = new AtenIntegers("size", [.. output.Shape.Select(n => (long)n)]);
                var dtype = output.Type switch
                {
                    FxElementType.Float32 => ScalarType.Float32,
                    FxElementType.Float64 => ScalarType.Float64,
                    FxElementType.Bool => ScalarType.Bool,
                    FxElementType.Int64 => ScalarType.Int64,
                    FxElementType.Int32 => ScalarType.Int32,
                    FxElementType.Complex64 => ScalarType.Complex64,
                    _ => throw new InvalidDataException()
                };
                var args = new AtenArguments(size, new AtenType("dtype", dtype));
                steps.Add(count == 0 ? new(FxOp.Aten, -1, Call: new("zeros", "", [], args)) :
                    new(FxOp.Aten, 0, Call: new("new_zeros", "", [0], args)));
            }
        }
        int first = count + steps.Count;
        int[] slots = observer ? [0, 1, 2, .. Enumerable.Range(count, steps.Count)] : [.. Enumerable.Range(0, first)];
        if (pure.Name == "_weight_int4pack_mm_for_cpu")
        {
            steps.Add(new(FxOp.Aten, 1, Call: new("_convert_weight_to_int4pack_for_cpu", "", [1],
                new(new AtenInteger("innerKTiles", 2)))));
            slots[1] = first++;
        }
        var step = new FxStep(FxOp.Aten, first == 0 ? -1 : 0, Call: new(schema.Name, schema.Overload, slots, sample.Arguments));
        steps.AddRange(AtenOperations.IsAffineList(pure) ? step.PartitionResults(ports) : step.TupleResults() ?? [step]);
        if (AtenOperations.ImmediateWidening(schema.Name) is { } widened)
            steps.Add(new(FxOp.Aten, first, Call: new("_to_copy", "", [first],
                new(new AtenType("dtype", widened)))));
        else if (NeedsCopy(schema))
            for (int i = first; i < first + ports; ++i)
                steps.Add(new(FxOp.Aten, i, Call: new("clone", "", [i], new())));
        var plan = new FxRegion(0, count, steps, [.. Enumerable.Range(count + steps.Count - ports, ports)]);
        var binding = FxBinding.ForExecution(plan, sample.Inputs, 1 << 20, false, default);
        if (binding.Program.Steps.Length != (NeedsCopy(schema) ? 2 : 1) * ports ||
            binding.Program.Steps.Take(ports).Any(s => !ReferenceEquals(schema, s.Contract?.Schema)))
            throw new InvalidDataException("Matrix projections lost their exact contracts.");
        var actual = new FxRegionExecutor(runtime, default, 1 << 20).Execute(plan, sample.Inputs, default);
        if (actual.Count != ports) throw new InvalidDataException("Wrong matrix arity.");
        for (int i = 0; i < ports; ++i)
        {
            var a = actual[i];
            var e = sample.Results[i];
            if (a.Type != e.Type || a.ChannelAxis != e.ChannelAxis || !a.Shape.SequenceEqual(e.Shape) || a.Data.Length != e.Data.Length)
                throw new InvalidDataException("Incorrect matrix dtype or shape.");
            if (schema.Name == "chalf")
            {
                if (!SameHalfComplex(e, a)) throw new InvalidDataException("Incorrect ComplexHalf rounding.");
                continue;
            }
            if (e.Type is FxElementType.Float32 or FxElementType.Complex64)
            {
                var x = MemoryMarshal.Cast<byte, float>(a.Data);
                var y = MemoryMarshal.Cast<byte, float>(e.Data);
                for (int j = 0; j < y.Length; ++j)
                    if (!float.IsFinite(x[j]) || Math.Abs(x[j] - y[j]) > 1e-5 * Math.Max(1, Math.Abs(y[j])))
                        throw new InvalidDataException($"Incorrect matrix projection {i}, element {j}: expected {y[j]}, observed {x[j]}.");
            }
            else if (!a.Data.SequenceEqual(e.Data)) throw new InvalidDataException("Incorrect matrix index or status.");
        }
    }

    private sealed record Sample(FxTensor[] Inputs, AtenArguments Arguments, FxTensor[] Results);

    private static FxTensor F(int[] dimensions, params float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor C(int[] dimensions, params float[] pairs) =>
        new(FxElementType.Complex64, dimensions, MemoryMarshal.AsBytes(pairs.AsSpan()).ToArray());
    private static FxTensor I(int[] dimensions, params int[] values) =>
        new(FxElementType.Int32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static bool SameHalfComplex(FxTensor expected, FxTensor actual)
    {
        if (expected.Type != FxElementType.Complex64 || actual.Type != expected.Type ||
            !expected.Shape.AsSpan().SequenceEqual(actual.Shape) || expected.Data.Length != actual.Data.Length)
            return false;
        var left = MemoryMarshal.Cast<byte, float>(expected.Data);
        var right = MemoryMarshal.Cast<byte, float>(actual.Data);
        for (int i = 0; i < left.Length; ++i)
            if (BitConverter.SingleToUInt32Bits(left[i]) != BitConverter.SingleToUInt32Bits(right[i]) &&
                !(float.IsNaN(left[i]) && float.IsNaN(right[i]))) return false;
        return true;
    }

    private static Sample ComplexExample(string name)
    {
        float[] pairs = [3, 4, -4, 3, -2, 0, 1.5f, -1.25f];
        var complex = C([2, 2], pairs);
        var plain = F([2, 2, 2], pairs);
        var real = F([2, 2], 3, -4, -2, 1.5f);
        var imaginary = F([2, 2], 4, 3, 0, -1.25f);
        return name switch
        {
            "tensor" or "as_tensor" => new([], new(new AtenComplex("t", -3.25, 1.75)), [C([], -3.25f, 1.75f)]),
            "_cast_Int" => new([F([4], 1500.25f, -31004.75f, -1.5f, 0)], new(), [I([4], 1500, -31004, -1, 0)]),
            "_cast_Byte" => new([F([4], 1.75f, -.25f, 127.5f, 255.25f)], new(), [F([4], 1, 0, 127, 255)]),
            "_cast_Char" => new([F([4], -128.5f, -1.25f, .5f, 127.25f)], new(), [F([4], -128, -1, 0, 127)]),
            "_cast_Short" => new([F([4], -32768.5f, 513.75f, .5f, 32767.5f)], new(),
                [F([4], -32768, 513, 0, 32767)]),
            "_autocast_to_reduced_precision" => new([F([4], 2049f, -2051f, 65519f, 1.00048828125f)],
                new(new AtenFlag("cuda_enabled", false), new AtenFlag("cpu_enabled", true),
                    new AtenType("cuda_dtype", ScalarType.Float16), new AtenType("cpu_dtype", ScalarType.Float16)),
                [F([4], 2048f, -2052f, 65504f, 1f)]),
            "_cast_Half" => new([F([4], .125f, -1.00146484375f, 65519f, 1.00048828125f)], new(),
                [F([4], .125f, -1.001953125f, 65504f, 1f)]),
            "complex" => new([real, imaginary], new(), [complex]),
            "chalf" => new([C([7], 1.00048828125f, -1.00146484375f, 65504f, 65519f, 65520f, -65520f,
                MathF.ScaleB(1, -24), -MathF.ScaleB(1, -25), 0f, -0f, float.PositiveInfinity, float.NegativeInfinity,
                float.NaN, -2.0003f)], new(), [C([7], 1f, -1.001953125f, 65504f, 65504f,
                float.PositiveInfinity, float.NegativeInfinity, MathF.ScaleB(1, -24), -0f, 0f, -0f,
                float.PositiveInfinity, float.NegativeInfinity, float.NaN, -2f)]),
            "imag" => new([complex], new(), [imaginary]),
            "_conj" or "_conj_copy" =>
                new([complex], new(), [C([2, 2], 3, -4, -4, -3, -2, -0f, 1.5f, 1.25f)]),
            "isreal" => new([complex], new(), [new(FxElementType.Bool, [2, 2], [0, 0, 1, 0])]),
            "view_as_real" or "view_as_real_copy" => new([complex], new(), [plain]),
            "view_as_complex" or "view_as_complex_copy" => new([plain], new(), [complex]),
            "angle" => new([complex], new(), [F([2, 2], .92729522f, 2.49809154f, MathF.PI, -.69473828f)]),
            "polar" => new([F([4], 3, 1.25f, .5f, 2), F([4], MathF.PI / 2, MathF.PI, 0, -MathF.PI / 2)],
                new(), [C([4], 0, 3, -1.25f, 0, .5f, 0, 0, -2)]),
            _ => throw new InvalidDataException()
        };
    }

    private static Sample Matrix(LibrarySchema op)
    {
        if (ComplexPair(op)) return ComplexExample(op.Name);
        var a = F([2, 2], 4, 2, 2, 5);
        var l = F([2, 2], 2, 0, 1, 2);
        var b = F([2, 1], 6, 7);
        var x = F([2, 1], 1, 1);
        var inverse = F([2, 2], .3125f, -.125f, -.125f, .25f);
        var lu = F([2, 2], 4, 2, .5f, 4);
        var pivots = I([2], 1, 2);
        var identity = F([2, 2], 1, 0, 0, 1);
        var status = I([], 0);
        var lower = new AtenArguments(new AtenFlag("upper", false));
        var qr = F([2, 2], 3, -4, 4, 3);
        var q = F([2, 2], -.6f, -.8f, -.8f, .6f);
        var packed = F([2, 2], -5, 0, .5f, 5);
        var tau = F([2], 1.6f, 0);
        var diagonal = F([2, 2], 4, 0, 0, 2);
        switch (op.Name)
        {
            case "fft_fftfreq": return new([], new(new AtenInteger("n", 4), new AtenNumber("d", .5)),
                [F([4], 0, .5f, -1, -.5f)]);
            case "fft_rfftfreq": return new([], new(new AtenInteger("n", 4), new AtenNumber("d", .5)),
                [F([3], 0, .5f, 1)]);
            case "_trilinear": return new([F([2], 1, 2), F([2, 2], 1, 2, 3, 4), F([2], 3, 4)],
                new(new AtenIntegers("expand1", [1]), new AtenIntegers("expand2", []),
                    new AtenIntegers("expand3", [0]), new AtenIntegers("sumdim", [1])),
                [F([2], 11, 50)]);
            case "_grouped_mm":
                return new([
                    F([2, 2, 4], 1, 2, -1, 0, 0, 1, 1, -1, 2, -1, 0, 1, 1, 1, 1, 1),
                    F([2, 4, 4], 1, -1, 2, 3, 0, 1, -2, 1, 1, 1, 1, 1, 3, 0, -1, 2,
                        1, 2, 0, 0, 1, 1, 1, 0, 0, -1, 0, 0, 0, 0, 2, 1)
                ], new(new AtenType("out_dtype", ScalarType.Float32)),
                    [F([2, 2, 4], 0, 0, -3, 4, -2, 2, 0, 0, 1, 3, 1, 1, 2, 2, 3, 1)]);
            case "_int_mm":
                return new([new(FxElementType.Int8, [2, 2], [1, 255, 2, 3]),
                    new(FxElementType.Int8, [2, 1], [4, 253])], new(), [I([2, 1], 7, -1)]);
            case "_compute_linear_combination": return new([a, F([1, 2], 3, -2)], new(), [F([1, 2], 8, -4)]);
            case "linalg_cholesky":
            case "cholesky": return new([a], new(), [l]);
            case "linalg_cholesky_ex": return new([a], new(), [l, status]);
            case "cholesky_inverse": return new([l], new(), [inverse]);
            case "_cholesky_solve_helper":
            case "cholesky_solve": return new([b, l], lower, [x]);
            case "linalg_solve_triangular": return new([l, b], lower, [F([2, 1], 3, 2)]);
            case "triangular_solve": return new([b, l], lower, [F([2, 1], 3, 2), l]);
            case "inverse":
            case "linalg_inv": return new([a], new(), [inverse]);
            case "linalg_inv_ex": return new([a], new(), [inverse, status]);
            case "linalg_solve": return new([a, b], new(), [x]);
            case "linalg_solve_ex": return new([a, b], new(), [x, status]);
            case "_linalg_solve_ex": return new([a, b], new(), [x, lu, pivots, status]);
            case "linalg_lu_factor": return new([a], new(), [lu, pivots]);
            case "linalg_ldl_factor": return new([a], new(), [F([2, 2], 4, 0, .5f, 4), pivots]);
            case "linalg_ldl_factor_ex": return new([F([2, 2], 0, 3, 3, 0)], new(),
                [F([2, 2], 0, 0, 3, 0), I([2], -2, -2), status]);
            case "linalg_ldl_solve": return new([F([2, 2], 0, 0, 3, 0), I([2], -2, -2), F([2, 1], 6, 9)], new(),
                [F([2, 1], 3, 2)]);
            case "linalg_eig": return new([diagonal], new(),
                [C([2], 4, 0, 2, 0), C([2, 2], 1, 0, 0, 0, 0, 0, 1, 0)]);
            case "_linalg_eigvals":
            case "linalg_eigvals": return new([F([2, 2], 0, -2, 2, 0)], new(), [C([2], 0, 2, 0, -2)]);
            case "linalg_lstsq": return new([F([3, 2], 4, 0, 0, 2, 0, 0), F([3, 1], 8, 6, 3)],
                new(new AtenText("driver", "gelsd")), [F([2, 1], 2, 3), F([1], 9),
                    new(FxElementType.Int64, [], BitConverter.GetBytes(2L)), F([2], 4, 2)]);
            case "_lu_with_info":
            case "linalg_lu_factor_ex": return new([a], new(), [lu, pivots, status]);
            case "linalg_lu":
            case "lu_unpack": return new(op.Name == "lu_unpack" ? [lu, pivots] : [a], new(),
                [identity, F([2, 2], 1, 0, .5f, 1), F([2, 2], 4, 2, 0, 4)]);
            case "linalg_lu_solve": return new([lu, pivots, b], new(), [x]);
            case "lu_solve": return new([b, lu, pivots], new(), [x]);
            case "_linalg_det": return new([a], new(), [F([], 16), lu, pivots]);
            case "_linalg_slogdet": return new([a], new(), [F([], 1), F([], MathF.Log(16)), lu, pivots]);
            case "choose_qparams_optimized":
                return new([F([26], [-8, 8, .. Enumerable.Range(0, 24).Select(i => i % 2 == 0 ? -1.5f : 1.5f)])],
                    new(new AtenInteger("numel", 26), new AtenInteger("n_bins", 32), new AtenNumber("ratio", .75),
                        new AtenInteger("bit_width", 2)), [F([1], 6), F([1], -6)]);
            case "nuclear_norm":
                return op.Overload.Length == 0
                    ? new([F([2, 3], 3, 0, 0, 4, 0, 0)], new(), [F([], 5)])
                    : new([F([2, 2, 3], 3, 0, 0, 1, 2, 2, 0, 4, 0, 2, 4, 4)],
                        new(new AtenIntegers("dim", [0, -1]), new AtenFlag("keepdim", true)),
                        [F([1, 2, 1], 7, 3 * MathF.Sqrt(5))]);
            case "logdet": return new([a], new(), [F([], MathF.Log(16))]);
            case "slogdet":
            case "linalg_slogdet": return new([a], new(), [F([], 1), F([], MathF.Log(16))]);
            case "matrix_exp_backward":
                // A² = 0 leaves G + (AᵀG + GAᵀ) / 2 + AᵀGAᵀ / 6.
                return new([F([2, 2], 0, 1, 0, 0), F([2, 2], 2, 3, 4, 5)], new(),
                    [F([2, 2], 3.5f, 3, 8, 6.5f)]);
            case "linalg_matrix_exp":
            case "matrix_exp": return new([F([2, 2], 0, -2, 2, 0)], new(),
                [F([2, 2], MathF.Cos(2), -MathF.Sin(2), MathF.Sin(2), MathF.Cos(2))]);
            case "linalg_tensorinv": return new([a], new(new AtenInteger("ind", 1)), [inverse]);
            case "linalg_tensorsolve": return new([a, F([2], 6, 7)], new(), [F([2], 1, 1)]);
            case "qr":
            case "linalg_qr": return new([qr], new(), [q, F([2, 2], -5, 0, 0, 5)]);
            case "geqrf": return new([qr], new(), [packed, tau]);
            case "linalg_householder_product":
            case "orgqr": return new([packed, tau], new(), [q]);
            case "ormqr": return new([packed, tau, b], new(), [F([2, 1], -9.2f, -.6f)]);
            case "_linalg_eigh":
            case "linalg_eigh": return new([F([2, 2], 2, 0, 0, 4)], new(), [F([2], 2, 4), identity]);
            case "linalg_eigvalsh": return new([F([2, 2], 3, 1, 1, 3)], new(), [F([2], 2, 4)]);
            case "_linalg_svd":
            case "linalg_svd":
            case "svd": return new([diagonal], new(), [identity, F([2], 4, 2), identity]);
            case "linalg_svdvals": return new([qr], new(), [F([2], 5, 5)]);
            case "linalg_cond":
                return op.Overload == "p_str"
                    ? new([diagonal], new(new AtenText("p", "fro")), [F([], 2.5f)])
                    : new([diagonal], new(), [F([], 2)]);
            case "pinverse": return new([a], new(), [inverse]);
            case "linalg_matrix_rank":
            case "linalg_pinv":
                bool rank = op.Name == "linalg_matrix_rank";
                FxTensor expected = rank ? new(FxElementType.Int64, [], BitConverter.GetBytes(2L)) : inverse;
                return op.Overload switch
                {
                    "tol_tensor" or "rcond_tensor" => new([a, F([], 1e-5f)], new(), [expected]),
                    "atol_rtol_tensor" => new([a, F([], 1e-5f), F([], 1e-5f)], new(), [expected]),
                    "atol_rtol_float" => new([a], new(new AtenNumber("atol", 1e-5), new AtenNumber("rtol", 1e-5)), [expected]),
                    _ => new([a], new(new AtenNumber(rank ? "tol" : "rcond", 1e-5)), [expected])
                };
            default: throw new InvalidDataException(op.Name);
        }
    }

    private static Sample Fourier(LibrarySchema op)
    {
        if (op.Name is "stft" or "istft")
        {
            var size = new AtenInteger("n_fft", 4);
            var hop = new AtenInteger("hop_length", 2);
            var request = new AtenFlag("return_complex", true);
            if (op.Overload == "center")
                return new([F([1, 4], 1, 2, 3, 4), F([4], 1, 1, 1, 1)],
                    new(size, hop, request, new AtenFlag("normalized", true), new AtenFlag("onesided", false)),
                    [C([1, 4, 3], 4, 0, 5, 0, 6, 0, 1, 0, -1, 1, 0, -1,
                        0, 0, -1, 0, 0, 0, 1, 0, -1, -1, 0, 1)]);
            var samples = F([6], 1, 2, -1, 0, 1, -2);
            var spectrum = C([3, 2], 1, 0, -1, 0, 2, -1, -2, -1, -1, 0, 1, 0);
            var window = F([4], 1, .5f, 1, .5f);
            return op.Name == "istft"
                ? new([spectrum, window], new(size, hop, new AtenFlag("center", false)), [samples])
                : new([samples, window], new(size, hop, request), [spectrum]);
        }
        bool multi = op.Name.EndsWith('2') || op.Name.EndsWith('n');
        int[] dims = multi ? [2, 2] : [4];
        var real = F(dims, 1, 2, 3, 4);
        var complex = C(dims, 1, 0, 2, 0, 3, 0, 4, 0);
        var full = multi ? C(dims, 10, 0, -2, 0, -4, 0, 0, 0) : C(dims, 10, 0, -2, 2, -2, 0, -2, -2);
        var half = multi ? full : C([3], 10, 0, -2, 2, -2, 0);
        var arguments = new AtenIntegers("dim", [0]);
        var none = new AtenInteger("normalization", 0);
        return op.Name switch
        {
            "_fft_r2c" => new([real], new(arguments, none, new AtenFlag("onesided", true)), [half]),
            "_fft_c2c" => new([complex], new(arguments, none, new AtenFlag("forward", true)), [full]),
            "_fft_c2r" => new([half], new(arguments, new AtenInteger("normalization", 2),
                new AtenInteger("last_dim_size", 4)), [real]),
            "fft_fftshift" or "fft_ifftshift" => new([real], new(), [F([4], 3, 4, 1, 2)]),
            "fft_fft" or "fft_fft2" or "fft_fftn" => new([real], new(), [full]),
            "fft_ifft" or "fft_ifft2" or "fft_ifftn" => new([full], new(), [complex]),
            "fft_rfft" or "fft_rfft2" or "fft_rfftn" => new([real], new(), [half]),
            "fft_irfft" or "fft_irfft2" or "fft_irfftn" => new([half], new(), [real]),
            "fft_hfft" or "fft_hfft2" or "fft_hfftn" => new([half], new(new AtenText("norm", "forward")),
                [multi ? real : F([4], 1, 4, 3, 2)]),
            "fft_ihfft" or "fft_ihfft2" or "fft_ihfftn" => new([real], new(new AtenText("norm", "forward")),
                [multi ? full : C([3], 10, 0, -2, -2, -2, 0)]),
            _ => throw new InvalidDataException(op.Name)
        };
    }
}
