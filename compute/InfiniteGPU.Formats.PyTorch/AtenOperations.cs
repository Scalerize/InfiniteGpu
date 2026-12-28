using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Formats.PyTorch;

/// <summary>Exact, versioned ATen signatures. A match still requires binding shapes and values.
/// A stateful source additionally requires an independent proof that its write cannot escape.</summary>
public static partial class AtenOperations
{
    private static ChannelRearrangement Rearrange(OperationKind kind, long factor) =>
        factor is < 1 or > int.MaxValue ? throw Invalid() :
        new(kind, factor, kind == ChannelShuffle ? BlockOrder.Dcr : BlockOrder.Crd);

    public static OperationKind? Kind(LibrarySchema schema)
    {
        if (schema is not { Dialect: "aten", Domain: "aten", Deprecated: false, Since: null } ||
            !ReferenceEquals(schema, Resolve(schema.Name, schema.Overload)) ||
            !Operations.TryGetValue((schema.Name, schema.Overload), out var kind) ||
            schema.Inputs.Length == 0 && schema.Name != LayerState && !IsAnyDequantize(schema) &&
            !SignalWindow.Supports(kind) && !IsEmptyCoo(schema) && !IsQuantizedAllocation(schema) &&
            kind is not (ConstantOfShape or EyeLike or OperationKind.Constant or OperationKind.Range or LinearSpace or LogSpace or OperationKind.RandomSample))
            return null;
        if (kind is OperationKind.CounterRandom or OperationKind.SobolSequence)
            return schema is { Name: "_sobol_engine_draw", Overload: "", WritesState: false,
                Inputs.Length: 2, Outputs.Length: 2 } ? OperationKind.SobolSequence : PrivateUpdateKind(schema);
        if (IsRandomActivation(schema.Name)) return kind;
        if (kind == RecurrentGradient) return LayerGradientTarget(schema) == null ? null : kind;
        if (schema.Name == LayerState) return StateTarget(schema) == null ? null : kind;
        if (schema.Name == LayerPack) return PackTarget(schema) == null ? null : kind;
        if (IsLayerWrapper(schema.Name)) return LayerTarget(schema) == null ? null : kind;
        if (IsBatchWrapper(schema)) return BatchTarget(schema) == null ? null : kind;
        if (kind == OperationKind.GradientScale) return ScalingPure(schema) == null ? null : kind;
        if (kind == OptimizerStep) return OptimizerPure(schema) == null ? null : kind;
        if (schema.Name == "set_data")
            return schema is { Overload: "", WritesState: true, Inputs.Length: 2, Outputs.Length: 0,
                Attributes.Length: 0 } ? kind : null;
        if (IsScanHelper(schema)) return ScanFunction(schema) == null ? null : kind;
        if (IsHistogramGrid(schema)) return GridFunction(schema) == null ? null : kind;
        if (IsPrivateObserver(schema)) return ObserverEquivalent(schema) == null ? null : kind;
        if (schema.WritesState && schema.Outputs.Length > 1)
            return TupleEquivalent(schema) == null ? null : kind;
        if (schema.Outputs is not [{ Type: "Tensor", Out: false }] && !IsMap(schema) &&
            !IsPartition(schema) && !IsCoordinateTuple(schema) && !IsListView(schema) && !IsAffineList(schema) &&
            !IsGradientList(schema) && !HasTensorProjections(schema, kind)) return null;
        if (schema.WritesState ? FunctionalEquivalent(schema) == null : schema.Inputs.Any(p => p.Out)) return null;
        return kind;
    }

    /// <summary>
    /// Match an existing non-mutating ATen overload. The operations handled by
    /// PrivateUpdateKind have no such overload. Both routes require proof that
    /// every destination is private and no write is externally observable.
    /// </summary>
    public static LibrarySchema? FunctionalEquivalent(LibrarySchema mutation)
    {
        if (IsRandomActivation(mutation.Name) && mutation.WritesState && Kind(mutation) == LeakyRelu)
            return Resolve("rrelu_with_noise_functional", "");
        if (ForwardLayer(mutation.Name) != null) return mutation.WritesState ? LayerGradientTarget(mutation) : null;
        if (mutation.Name == LayerState) return mutation.WritesState ? StateTarget(mutation) : null;
        if (mutation.Name == LayerPack) return mutation.WritesState ? PackTarget(mutation) : null;
        if (IsLayerWrapper(mutation.Name)) return mutation.WritesState ? LayerTarget(mutation) : null;
        if (IsBatchWrapper(mutation)) return mutation.WritesState ? BatchTarget(mutation) : null;
        if (IsScaling(mutation)) return mutation.WritesState ? ScalingPure(mutation) : null;
        if (IsOptimizer(mutation)) return mutation.WritesState ? OptimizerPure(mutation) : null;
        if (IsStorageReset(mutation) && mutation.WritesState) return Resolve("set", "");
        if (IsPrivateStorage(mutation) && mutation.WritesState) return Resolve("copy", "");
        if (IsScanHelper(mutation)) return ScanFunction(mutation);
        if (IsHistogramGrid(mutation)) return mutation.WritesState ? GridFunction(mutation) : null;
        if (IsShapeWrite(mutation)) return ShapeWriteEquivalent(mutation);
        if (IsInitializer(mutation)) return InitializerEquivalent(mutation);
        if (IsPrivateObserver(mutation)) return ObserverEquivalent(mutation);
        if (IsQuantizedAllocation(mutation)) return AllocationEquivalent(mutation);
        if (IsDenseAllocation(mutation)) return DenseAllocationEquivalent(mutation);
        if (IsHalfLinear(mutation)) return HalfEquivalent(mutation);
        if (IsSample(mutation)) return SampleEquivalent(mutation);
        if (IsCooDestination(mutation)) return CooEquivalent(mutation);
        if (IsPrivateFactory(mutation)) return FactoryEquivalent(mutation);
        if (mutation.Name == "polygamma_") return PolyGammaEquivalent(mutation);
        if (IsPartition(mutation)) return PurePartition(mutation);
        if (IsAffineList(mutation)) return PureAffineList(mutation);
        if (mutation is { Outputs.Length: > 1 }) return TupleEquivalent(mutation);
        if (mutation is { Mutable: true, Outputs.Length: 0 } && IsMap(mutation))
            return FunctionalMap(mutation);
        if (mutation is not { Mutable: true, Deprecated: false, Inputs.Length: > 0,
                Outputs: [{ Type: "Tensor", Out: false }] } ||
            !mutation.Inputs[^1].Out && !mutation.Name.EndsWith('_') ||
            !ReferenceEquals(mutation, Resolve(mutation.Name, mutation.Overload)) ||
            !Operations.TryGetValue((mutation.Name, mutation.Overload), out var kind) ||
            !Destination(mutation.Outputs[0])) return null;
        if (mutation.Inputs[0].Type != "Tensor" && !((kind is OperationKind.Concat or OperationKind.Stack or
                OperationKind.MultiDot or OperationKind.BlockDiagonal or OperationKind.ChunkConcat ||
                mutation.Name == "_nested_tensor_from_tensor_list") &&
                mutation.Inputs is [{ Type: "List[Tensor]", List: true }, { Out: true }])) return null;
        // FX slots contain tensors only. A leading scalar can precede the sole input
        // of an out variant, but it can never serve as the destination of an in-place call.
        if (mutation.Inputs[0].Position != 0 && !OrderedNumericalOutput(mutation) &&
            mutation is not { Name: "mkldnn_linear_backward_input", Overload: "out",
                Attributes: [{ Name: "input_size", Position: 0 }], Inputs: [{ Position: 1 }, { Position: 2 }, { Position: 3, Out: true }] } &&
            mutation is not
            {
                Attributes: [{ Name: "self", Type: "number", Position: 0, Required: true }],
                Inputs: [{ Name: "other" or "exponent", Position: 1, Nullable: false, List: false }, { Position: 2, Out: true }]
            } && !(kind == OperationKind.Constant && mutation is
            {
                Name: "fft_fftfreq" or "fft_rfftfreq", Overload: "out",
                Inputs: [{ Name: "out", Position: 2, Out: true }]
            }) && !(kind == OperationKind.IsIn && mutation is
            {
                Name: "isin", Overload: "Scalar_Tensor_out",
                Inputs: [{ Name: "test_elements", Position: 1, Nullable: false, List: false }, { Position: 4, Out: true }]
            } && mutation.Attributes.Any(a => a is { Name: "element", Type: "number", Position: 0, Required: true }))
            && !(kind == OperationKind.SearchSorted && mutation is
            {
                Name: "bucketize", Overload: "Scalar_out",
                Inputs: [{ Name: "boundaries", Position: 1, Nullable: false, List: false }, { Position: 4, Out: true }]
            } && mutation.Attributes.Any(a => a is { Name: "self", Type: "number", Position: 0, Required: true }))
            && !(kind == OperationKind.OrthogonalPolynomial && mutation is
            {
                Attributes: [{ Name: "x", Type: "number", Position: 0, Required: true }],
                Inputs: [{ Name: "n", Position: 1, Nullable: false, List: false }, { Position: 2, Out: true }]
            })) return null;
        bool output = mutation.Inputs[^1].Out;
        var target = output ? mutation.Inputs[^1] : mutation.Inputs[0];
        string destination = !output ? "self" : mutation.Overload switch
        {
            "grad_input" => "grad_input",
            "out" when mutation.Name is "huber_loss_backward" or "_softmax_backward_data" => "grad_input",
            "output" => "output",
            _ => "out"
        };
        if (!Destination(target) || target.Name != destination) return null;
        string name = output ? OutputFunction(mutation.Name, mutation.Overload) : FunctionalName(mutation.Name);
        var pure = Resolve(name, output ? OutputBase(name, mutation.Overload) : PureOverload(name, mutation.Overload));
        if (pure is not { WritesState: false, Outputs: [{ Alias: null }] } || Kind(pure) is not { } pureKind ||
            (kind == OperationKind.NumericMask ? pureKind is not (>= Equal and <= LessOrEqual or NotEqual) : pureKind != kind) ||
            !SameArguments(pure, mutation)) return null;
        if (output)
        {
            if (target.Position != mutation.Inputs.Length + mutation.Attributes.Length - 1 ||
                !pure.Inputs.AsSpan().SequenceEqual(mutation.Inputs.AsSpan()[..^1])) return null;
        }
        else if (pure.Inputs.Length != mutation.Inputs.Length ||
                 pure.Inputs[0] != mutation.Inputs[0] with
                 {
                     Alias = null, Name = kind == OperationKind.InactiveDropout ? "input" : mutation.Inputs[0].Name
                 } ||
                 !pure.Inputs.AsSpan(1).SequenceEqual(mutation.Inputs.AsSpan(1)) &&
                 !CompatibleIndexTwin(pure, mutation)) return null;
        return pure;
    }

    private static bool Destination(SchemaPort port) => port is
        { Type: "Tensor", Nullable: false, List: false, Alias: { Write: true, Before: ["a"], After: ["a"] } };

    // The destination of these out variants supplies tensor options that
    // are not exposed as arguments. The rewrite additionally checks that it is
    // a private allocation of the exact result shape and type on this device.
    private static bool SameArguments(LibrarySchema pure, LibrarySchema mutation)
    {
        if (pure.Attributes.SequenceEqual(mutation.Attributes)) return true;
        if (mutation.Overload != "out" || pure.Attributes.Length != mutation.Attributes.Length + 4)
            return false;
        int start = pure.Name switch
        {
            "fft_fftfreq" or "fft_rfftfreq" => 2,
            "_to_copy" or "ones_like" or "zeros_like" => 0,
            "full_like" or "new_ones" or "new_zeros" => 1,
            "new_full" => 2,
            _ => -1
        };
        if (start < 0 || mutation.Attributes.Length < start ||
            !pure.Attributes.AsSpan()[..start].SequenceEqual(mutation.Attributes.AsSpan()[..start])) return false;
        ReadOnlySpan<string> options = ["dtype", "layout", "device", "pin_memory"];
        for (int i = 0; i < options.Length; i++)
        {
            var option = pure.Attributes[start + i];
            if (option is not { Required: false, KeywordOnly: true, Nullable: true, HasDefault: true, Default: "null" } ||
                option.Name != options[i] || option.Position != start + i + pure.Inputs.Length) return false;
        }
        for (int i = start; i < mutation.Attributes.Length; i++)
        {
            var attribute = mutation.Attributes[i];
            if (!attribute.KeywordOnly || pure.Attributes[i + 4] != attribute with { Position = attribute.Position + 4 })
                return false;
        }
        return true;
    }

    public static LibrarySchema? Resolve(string name, string overload)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64 || overload == null || overload.Length > 64 ||
            name.Contains('.') || overload.Contains('.')) return null;
        var library = LibrarySchemas.Standard;
        return OperationCatalog.Standard.Aten(library.TorchVersion,
            overload.Length == 0 ? $"aten.{name}" : $"aten.{name}.{overload}")?.Schema;
    }

    /// <summary>Return the validated descriptor only. Use BindCall for execution to retain scalar and reordered operands.</summary>
    public static PortableOperation Bind(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs, AtenArguments arguments) =>
        BindCall(schema, inputs, arguments).Operation;

    private static bool HasTensorProjections(LibrarySchema schema, OperationKind? kind) =>
        schema.Name == WeightQuantization && kind == QuantizeLinear && schema.Outputs is
            [{ Type: "Tensor" }, { Type: "Tensor" }, { Type: "float" }, { Type: "int" }] ||
        schema.Name == "_sobol_engine_draw" && kind == OperationKind.SobolSequence ||
        schema.Name == "rrelu_with_noise_functional" && kind == LeakyRelu ||
        kind == RecurrentGradient && ForwardLayer(schema.Name) != null ||
        IsLayerWrapper(schema.Name) && kind == OperationKind.LSTM ||
        IsBatchWrapper(schema) && kind is BatchNormalization or BatchNormalizationGradient ||
        kind == OperationKind.Attention && DenseAttentionContract(schema) ||
        kind is CellUpdate or CellAdjoint && schema.Outputs.Length == new RecurrentCellStep(CellCase(schema.Name), 0).Ports &&
        schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        kind is OperationKind.ProductGradient or OperationKind.ConvolutionGradient &&
        schema.Outputs.Length == (schema.Name is "matmul_backward" or "mkldnn_linear_backward_weights" or
            "mps_convolution_transpose_backward" ? 2 : 3) &&
        schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        kind == OperationKind.Unique && schema.Name is "_unique" or "_unique2" or "unique_dim" or
            "unique_consecutive" or "unique_dim_consecutive" &&
        schema.Outputs.Length == (schema.Name == "_unique" ? 2 : 3) &&
        schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        kind == Shape && schema.Name == "_nested_compute_contiguous_strides_offsets" &&
        schema.Outputs.Length == 2 && schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        kind == FakeQuantize && schema.Name == "_fused_moving_avg_obs_fq_helper_functional" &&
        schema.Outputs.Length == 6 && schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        kind is FakeQuantize or FakeQuantizeGradient && IsAffineSimulation(schema) &&
        schema.Outputs.Length is 2 or 3 && schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        kind == LinearAlgebra && schema.Name == "_pack_sequence" && schema.Outputs is
            [{ Type: "Tensor" }, { Type: "Tensor" }, { Type: "Optional[Tensor]" }, { Type: "Optional[Tensor]" }] ||
        kind == LinearAlgebra && (schema.Outputs.Length is >= 2 and <= 4 ||
            schema.Name == "_sparse_semi_structured_tile" && schema.Outputs.Length == 5) &&
        schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        kind == OperationKind.EmbeddingBag && schema.Outputs.Length == 4 &&
        schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        kind is OperationKind recurrent && RecurrentLayer.Supports(recurrent) &&
        schema.Outputs.Length == (kind == LSTM ? 3 : 2) - (schema.Name.EndsWith("_cell", StringComparison.Ordinal) ? 1 : 0) &&
        schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        kind == BatchNormalizationGradient && schema.Name == "batch_norm_backward_reduce" &&
        schema.Outputs.Length == 4 && schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        schema.Name == "_native_batch_norm_legit_functional" && kind == BatchNormalization &&
        schema.Outputs.Length == 5 && schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        ((schema.Name, kind) is ("native_layer_norm", LayerNormalization) or
            ("native_layer_norm_backward", LayerNormalizationGradient) or
            ("native_group_norm", GroupNormalization) or
            ("native_batch_norm" or "_native_batch_norm_legit", BatchNormalization) or
            ("native_batch_norm_backward", BatchNormalizationGradient) or
            ("native_group_norm_backward", GroupNormalizationGradient) or
            ("_scaled_dot_product_flash_attention_for_cpu_backward", OperationKind.Attention) or
            ("_transform_bias_rescale_qkv", AttentionProjection)) &&
        schema.Outputs.Length == 3 && schema.Outputs.All(port => port is { Type: "Tensor", Alias: null, Out: false }) ||
        schema.Outputs is [{ Type: "Tensor", Alias: null, Out: false }, { Type: "Tensor", Alias: null, Out: false }] &&
        (kind is OperationKind.TopK or OperationKind.Extrema or CumulativeExtrema or IndexedMaxPool or FractionalPool or OrderStatistics or Frexp ||
        (schema.Name, kind) is
            ("batch_norm_stats" or "batch_norm_update_stats" or "batch_norm_gather_stats" or
                "batch_norm_gather_stats_with_counts", BatchNormalization) or
            ("_ctc_loss" or "_cudnn_ctc_loss", OperationKind.CtcLoss) or
            ("log_sigmoid_forward", LogSigmoid) or
            ("_fused_rms_norm", RMSNormalization) or
            ("_fused_rms_norm_backward", RMSNormalizationGradient) or
            ("grid_sampler_2d_backward" or "grid_sampler_3d_backward" or
             "_grid_sampler_2d_cpu_fallback_backward" or "cudnn_grid_sampler_backward", GridSampleGradient) or
            ("histogram", OperationKind.Histogram) or
            ("multilabel_margin_loss_forward", OperationKind.MarginObjective) or
            ("native_dropout", OperationKind.InactiveDropout) or
                (FusedDropout, OperationKind.MaskScale) or
            ("_prelu_kernel_backward", PReluGradient) or
            ("_scaled_dot_product_attention_math" or "_scaled_dot_product_flash_attention_for_cpu", OperationKind.Attention) or
            ("_native_multi_head_attention", SelfAttention) or
            ("_weight_norm_interface", WeightNormalization) or
            ("_weight_norm_interface_backward" or "_weight_norm_differentiable_backward", WeightNormalizationGradient) or
            ("nll_loss_forward" or "nll_loss2d_forward", OperationKind.NegativeLogLikelihoodLoss) or
            ("std_mean", OperationKind.StandardDeviation) or ("var_mean", OperationKind.Variance));

    private static CellVariant CellCase(string name) => name switch
    {
        "_thnn_fused_gru_cell" => CellVariant.Gru,
        "_thnn_fused_lstm_cell" => CellVariant.Lstm,
        "_thnn_fused_gru_cell_backward" => CellVariant.GruGradient,
        "_thnn_fused_lstm_cell_backward" => CellVariant.LstmGradient,
        "_thnn_fused_lstm_cell_backward_impl" => CellVariant.LstmGradientImpl,
        "_thnn_differentiable_gru_cell_backward" => CellVariant.GruDifferentiable,
        "_thnn_differentiable_lstm_cell_backward" => CellVariant.LstmDifferentiable,
        _ => throw Unsupported()
    };

    // Both gate gradients and both bias gradients of the composite LSTM
    // backward are pairs of aliases. Only immutable, internal uses are safe.
    private static bool SharedCellGradients(LibrarySchema schema) =>
        schema.Name is "_thnn_fused_lstm_cell_backward" or "_thnn_differentiable_lstm_cell_backward";

    // Some composite ATen schemas omit an alias annotation even though their implementation
    // can return the original tensor or a view of it. They must not be used as private storage.
    public static bool MayAliasInput(LibrarySchema schema) => schema.WritesState || IsHostTransfer(schema) ||
        IsPrivateStorage(schema) || schema.Name is "_copy_from" or "_copy_from_and_resize" or "_no_grad_embedding_renorm_" ||
        SharedCellGradients(schema) ||
        schema.Name is "q_per_channel_scales" or "q_per_channel_zero_points" or "numpy_T" or "_saturate_weight_to_fp16" ||
        IsListView(schema) || IsComponentView(schema) || schema.Name == "_reshape_from_tensor" ||
        schema.Name is "_foobar" or "_test_parallel_materialize" or "_test_string_default" ||
        schema.Name.StartsWith("_test_optional_", StringComparison.Ordinal) ||
        schema is { Name: "set", Overload: "source_Tensor" } ||
        IsPartition(schema) && !PartitionCopies(schema) ||
        schema.Outputs is not [{ Alias: null }] && !HasTensorProjections(schema, Kind(schema)) ||
        schema.Name is "dropout" or "alpha_dropout" or "feature_dropout" or "feature_alpha_dropout" ||
        schema.Name is "atleast_1d" or "atleast_2d" or "atleast_3d" or "_unsafe_view" or
            "type_as" or "_cast_Long" or "_cast_Float";

    public static AtenBinding BindCall(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments, bool internalView = false, int output = 0,
        int listLength = 0, ReadOnlySpan<long> positions = default)
    {
        if (Kind(schema) is not { } kind || schema.WritesState || IsMap(schema) ||
            kind == RecurrentGradient || schema.Name is LayerPack or LayerState ||
            schema.Name == "_no_grad_embedding_renorm_" ||
            IsQuantizedAllocation(schema) || IsDenseAllocation(schema) || IsHalfLinear(schema) || IsByteLinear(schema) ||
            IsBlockedLayout(schema.Name) || IsByteCell(schema.Name) || IsTensorListLayer(schema) ||
            schema.Name is "_wrapped_linear_prepack" or "_wrapped_quantized_linear_prepacked" ||
            schema.Name is "fbgemm_pack_quantized_matrix" or "_make_dep_token" ||
            schema.Name is "_unsafe_masked_index" or "_unsafe_masked_index_put_accumulate" ||
            IsPrivateStorage(schema) || schema.Name is "_copy_from" or "_copy_from_and_resize" ||
            schema.Name is "_convert_weight_to_int4pack" or "_weight_int4pack_mm" ||
            schema.Name is "_cslt_compress" or "_cslt_sparse_mm" ||
            schema.Name is "_add_batch_dim" or "_remove_batch_dim" ||
            schema.Name is "fbgemm_pack_gemm_matrix_fp16" or "slice_inverse" or
                "_dyn_quant_pack_4bit_weight" or "_dyn_quant_matmul_4bit")
            throw Unsupported();
        if (schema is { Name: "einsum", Overload: "sublist" })
        {
            arguments.Validate(schema);
            return BindCall(Resolve("einsum", "")!, inputs, arguments, internalView, output, listLength, positions);
        }
        if (IsLayerWrapper(schema.Name))
            return listLength == 0 && positions.IsEmpty ? BindLayerWrapper(schema,inputs,arguments,output) : throw Invalid();
        if (kind == OperationKind.SobolSequence)
            return listLength == 0 && positions.IsEmpty ? BindDigitalSequence(schema,inputs,arguments,output) : throw Invalid();
        if (schema.Name == FusedDropout)
            return listLength == 0 && positions.IsEmpty ? BindFusedDropout(schema, inputs, arguments, output) : throw Invalid();
        if (IsRandomActivation(schema.Name))
            return listLength == 0 && positions.IsEmpty ? RandomActivation(schema,inputs,arguments,output) : throw Invalid();
        if (kind == OperationKind.RandomSample)
        {
            if (output != 0 || listLength != 0 || !positions.IsEmpty) throw Invalid();
            return DrawCall(schema, inputs, arguments);
        }
        if (IsAnyDequantize(schema))
        {
            arguments.Validate(schema);
            if (!positions.IsEmpty || inputs.Any(i => i is not { IsAffineQuantized: true })) throw Invalid();
            return BindAffineList(schema, inputs, arguments, output, listLength);
        }
        if (schema.Inputs.Length == 0)
        {
            if (schema.Name == "_efficientzerotensor" && !internalView) throw Unsupported();
            if (inputs.Count != 0 || output != 0 || listLength != 0 || !positions.IsEmpty) throw Invalid();
            if (IsEmptyCoo(schema))
                return internalView ? SparseConstructor(schema, inputs, arguments) : throw Unsupported();
            return Construct(schema, arguments);
        }
        if (inputs.Count is < 1 or > 4096 || inputs.Any(i => i == null) ||
            !RecurrentLayer.Supports(kind) && !IsGradientList(schema) && !IsListView(schema) &&
            DenseAttentionArity(schema.Name) == 0 &&
            schema.Name is not ("_histogramdd_from_bin_tensors" or "histogramdd") &&
            !IsCoordinateList(schema) && !schema.Inputs[0].List && (inputs.Count > schema.Inputs.Length ||
                inputs.Count < schema.Inputs.Count(i => !i.Nullable))) throw Invalid();
        arguments.Validate(schema);
        if (schema.Name == WeightQuantization)
        {
            if (listLength != 0 || !positions.IsEmpty || output is not (0 or 1) || inputs.Count != 1)
                throw Invalid();
            var quantizer = new QuantizedTensorOperation(output == 0 ? AffineFunction.WeightQuantize :
                AffineFunction.RowOffsets, signed: true);
            return new(quantizer, [0], [], RegionShapes.Infer(quantizer, [inputs[0]]));
        }
        if (IsBatchWrapper(schema))
            return listLength == 0 && positions.IsEmpty ? BatchWrapper(schema, inputs, arguments, output) : throw Invalid();
        if (IsStructuredTile(schema.Name))
            return listLength == 0 && positions.IsEmpty ? StructuredTile(schema, inputs, arguments, output) : throw Invalid();
        if (IsStructuredMatrix(schema.Name))
            return listLength == 0 && positions.IsEmpty ? StructuredMatrix(schema, inputs, arguments, output) : throw Invalid();
        if (IsPhysicalWeight(schema.Name))
            return output == 0 && listLength == 0 && positions.IsEmpty
                ? PhysicalWeight(schema, inputs, arguments) : throw Invalid();
        if (IsScaledProduct(schema.Name))
            return output == 0 && listLength == 0 && positions.IsEmpty
                ? ScaledMatrix(schema, inputs, arguments) : throw Invalid();
        if (schema is { Name: "mm" or "bmm" or "addmm" or "baddbmm", Overload: "dtype" })
        {
            // Same-type FP32 only. An explicit output type grants no mixed-precision conversion.
            int productRank = schema.Name is "bmm" or "baddbmm" ? 3 : 2;
            if (arguments.Get("out_dtype") is not AtenType { Value: ScalarType.Float32 } ||
                inputs.Any(t => t.Type != ScalarType.Float32 || t.Dimensions.Length != productRank || t.VariableAxis != null) ||
                productRank == 3 && inputs.Any(t => t.Dimensions[0] != inputs[0].Dimensions[0]) ||
                inputs.Count == 3 && (inputs[0].Dimensions[^2] != inputs[1].Dimensions[^2] ||
                    inputs[0].Dimensions[^1] != inputs[2].Dimensions[^1])) throw Unsupported();
        }
        if (IsHistogramGrid(schema))
        {
            if (!positions.IsEmpty || inputs[0].Dimensions is not [_, .., var gridAxes] ||
                gridAxes is < 1 or > 8 || listLength != gridAxes + (schema.Name == "histogramdd" ? 1 : 0) ||
                (uint)output >= listLength || schema.Overload == "TensorList_bins" && !internalView && output > 0)
                throw Unsupported();
            return Distribute(schema, inputs, arguments, output);
        }
        if (IsCoordinateTuple(schema))
        {
            if (!positions.IsEmpty || inputs.Count != 1 || listLength != inputs[0].Dimensions.Length ||
                (uint)output >= listLength || schema.Name == "where" && inputs[0].Type != ScalarType.Bool)
                throw Invalid();
            return TerminalSelection(schema, kind, inputs, arguments, output);
        }
        if (IsGradientList(schema))
        {
            if (!positions.IsEmpty) throw Invalid();
            return GradientElement(schema, inputs, arguments, output, listLength);
        }
        if (IsScaling(schema))
        {
            if (!positions.IsEmpty || listLength != 0) throw Invalid();
            return BindScale(schema, inputs, arguments, output);
        }
        if (IsAffineList(schema))
            return positions.IsEmpty ? BindAffineList(schema, inputs, arguments, output, listLength) : throw Invalid();
        if (IsListView(schema))
        {
            if (!internalView) throw Unsupported();
            if (!positions.IsEmpty) throw Invalid();
            return ListView(schema, kind, inputs, arguments, output, listLength);
        }
        if (IsPartition(schema))
        {
            if (!internalView && MayAliasInput(schema)) throw Unsupported();
            return PartitionCall(schema, inputs, arguments, output, listLength, positions);
        }
        if (schema.Name == "_reshape_from_tensor")
        {
            if (!internalView || output != 0 || listLength != 0 || inputs.Count != 2 ||
                inputs[0].Type != ScalarType.Float32 || inputs[1].Type != ScalarType.Int64 ||
                inputs[1].Dimensions is not [var axes] || axes != positions.Length ||
                positions.Length is < 1 or > 8 || positions.Contains(0L)) throw Unsupported();
            var dynamicShape = new ShapeTransform(Reshape, positions);
            return new(dynamicShape, [0], [], RegionShapes.Infer(dynamicShape, [inputs[0]]));
        }
        if (schema is { Name: "narrow", Overload: "Tensor" })
        {
            if (!internalView || output != 0 || listLength != 0 || inputs.Count != 2 ||
                inputs[0].Type != ScalarType.Float32 || inputs[1] is not { Type: ScalarType.Int64, Dimensions.Length: 0 } ||
                positions.Length != 1) throw Unsupported();
            var selection = SliceCall("narrow", inputs[0], new([.. arguments.Values, new AtenInteger("start", positions[0])]));
            return new(selection, [0], [], RegionShapes.Infer(selection, [inputs[0]]));
        }
        if ((uint)output >= schema.Outputs.Length || listLength != 0 || !positions.IsEmpty) throw Invalid();
        if (IsSpatialKernel(schema)) return SpatialKernel(schema, inputs, arguments, output);
        if (schema.Name is "resize" or "resize_as" or "_resize_output")
        {
            // Generated functional resize starts with a dense clone. Preserve
            // its storage exactly, including the number and order of elements.
            if (inputs[0].Type != ScalarType.Float32 || inputs.Any(i => i.VariableAxis.HasValue)) throw Unsupported();
            var mutable = Resolve(schema.Name + "_", "")!;
            var options = ShapeWriteArguments(mutable, arguments);
            var target = ShapeWriteEquivalent(mutable) ?? throw Unsupported();
            var bound = BindCall(target, inputs, options, true);
            if (bound.Result.Bytes != inputs[0].Bytes) throw Unsupported();
            return bound;
        }
        if (kind == OptimizerStep) return BindOptimizer(schema, inputs, arguments, output);
        if (IsDiagnostic(schema)) return BindDiagnostic(schema, inputs, arguments, internalView);
        if (kind == OperationKind.Attention && DenseAttentionArity(schema.Name) != 0 &&
            schema.Name != "_scaled_dot_product_attention_math_for_mps")
            return DenseAttention(schema, inputs, arguments, output);
        if (schema is { Name: "set", Overload: "source_Tensor" })
        {
            // Only a private value copy of an equally shaped source is observable.
            if (!internalView || inputs.Count != 2 || inputs[0].Type != ScalarType.Float32 ||
                inputs[0].VariableAxis != null || !inputs[0].Matches(inputs[1])) throw Unsupported();
            return BindCall(Resolve("copy", "")!, inputs, new(), true);
        }
        if (IsHostTransfer(schema))
        {
            if (!internalView || inputs.Count != 1 || inputs[0].Type != ScalarType.Float32 ||
                inputs[0].VariableAxis != null || arguments.Flag("non_blocking") ||
                arguments.Get("device") is not (null or AtenNone or AtenText { Value: "cpu" }) ||
                arguments.Get("memory_format") is not (null or AtenNone)) throw Unsupported();
            return kind == OperationKind.Cast
                ? ConvertType(schema, inputs, arguments, true)
                : new(new TensorOperation(OperationKind.Identity), [0], [], inputs[0]);
        }
        if (schema.Name == "combinations")
        {
            var combinations = new CombinationRows(arguments.Integer("r", 2), arguments.Flag("with_replacement"));
            return new(combinations, [0], [], RegionShapes.Infer(combinations, [inputs[0]]));
        }
        if (schema.Name == "_new_zeros_with_same_feature_meta")
        {
            long prefix = arguments.Integer("self_num_batch_dims");
            if (inputs.Count != 2 || inputs.Any(t => t.Type != ScalarType.Float32) ||
                (ulong)prefix > (ulong)inputs[0].Dimensions.Length || prefix + inputs[1].Dimensions.Length > 8)
                throw Unsupported();
            var zeros = new DenseFill([.. inputs[0].Dimensions.AsSpan()[..(int)prefix], .. inputs[1].Dimensions], 0f);
            return new(zeros, [0], [], RegionShapes.Infer(zeros, [inputs[0]]));
        }
        if (schema.Name is "_cast_Double" or "float_power" ||
            schema.Name == "clone" && inputs is [{ Type: ScalarType.Float64 }])
            return PrecisionCall(schema, inputs, arguments);
        if (IsCoordinateList(schema)) return BindCoordinates(kind, inputs, arguments);
        if (kind is CtcLoss or CtcGradient)
        {
            var lengths = arguments.Axes("input_lengths");
            var labels = arguments.Axes("target_lengths");
            bool dynamicLengths = schema.Overload == "Tensor";
            if (dynamicLengths != (lengths.Length == 0) || lengths.Length != labels.Length ||
                arguments.Integer("blank") is < 0 or > int.MaxValue) throw Invalid();
            var port = schema.Name switch
            {
                "_cudnn_ctc_loss" => output == 0 ? CtcPort.PackedLoss : CtcPort.PackedGradient,
                "_ctc_loss" => output == 0 ? CtcPort.NegativeLogLikelihood : CtcPort.LogAlpha,
                "_ctc_loss_backward" => CtcPort.Gradient,
                _ => CtcPort.Loss
            };
            var alignment = new CtcAlignment(port, (int)arguments.Integer("blank"),
                port == CtcPort.Loss ? ReductionMode(arguments) : LossReduction.None,
                arguments.Flag("zero_infinity"), lengths, labels);
            return new(alignment, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(alignment, [.. inputs]));
        }
        if (kind is CellUpdate or CellAdjoint)
        {
            if (SharedCellGradients(schema) && !internalView ||
                inputs.Count != schema.Inputs.Length ||
                schema.Attributes.Length != 0 && !arguments.Flag("has_bias")) throw Unsupported();
            var projection = new RecurrentCellStep(CellCase(schema.Name), output);
            return new(projection, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(projection, [.. inputs]));
        }
        if (schema.Name is "_scaled_dot_product_flash_attention_for_cpu" or
            "_scaled_dot_product_flash_attention_for_cpu_backward")
        {
            bool backward = schema.Outputs.Length == 3;
            if (arguments.Number("dropout_p", 0) != 0) throw Unsupported();
            var layer = new Attention(arguments.Flag("is_causal"), arguments.Get("scale") is null or AtenNone
                ? null : FloatLiteral(arguments.Get("scale")), inputs.Count == (backward ? 7 : 4));
            var projection = new AttentionResult(layer, output, backward);
            return new(projection, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(projection, [.. inputs]));
        }
        if (kind is OperationKind.ProductGradient or OperationKind.ConvolutionGradient || schema.Name == "conv_tbc")
            return AdjointCall(schema, inputs, arguments, output);
        if (kind is OperationKind.SegmentReduction or OperationKind.SegmentGradient or OperationKind.EmbeddingRenorm)
            return BindRows(kind, inputs, arguments);
        if (kind is OperationKind.NonZero or OperationKind.Compress or OperationKind.Unique)
            return TerminalSelection(schema, kind, inputs, arguments, output);
        if (kind is OperationKind.Histogram or OperationKind.BinCount)
            return Distribute(schema, inputs, arguments, output);
        if (kind is OperationKind.MarginObjective or OperationKind.MarginGradient)
        {
            long power = arguments.Integer("p", 1);
            if (power is not (1 or 2)) throw Invalid();
            bool labels = schema.Name.StartsWith("multilabel_", StringComparison.Ordinal);
            bool weights = !labels && inputs.Count == schema.Inputs.Length;
            var objective = new MarginObjective(output == 1 ? OperationKind.MarginTargets : kind, ReductionMode(arguments),
                labels, weights, power == 2, (float)arguments.Number("margin", 1));
            return new(objective, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(objective, [.. inputs]));
        }
        if (kind is OperationKind.Covariance or OperationKind.Correlation)
        {
            if (inputs.Count != 1) throw Unsupported();
            var sample = new CovarianceMatrix(kind, arguments.Integer("correction", 1));
            return new(sample, [0], [], RegionShapes.Infer(sample, [inputs[0]]));
        }
        if (IsSparseIndex(schema)) return BindSparseIndex(schema, inputs, arguments, output);
        if (IsSparseConstructor(schema))
            return internalView ? SparseConstructor(schema, inputs, arguments) : throw Unsupported();
        if (IsSparseConsumer(schema)) throw Unsupported();
        if (!internalView && NeedsPrivateTypedCopy(schema.Name) ||
            kind == LinearAlgebra && arguments.Flag("non_blocking") ||
            schema.Name == "chalf" && arguments.Values.Length != 0) throw Unsupported();
        if (kind == LinearAlgebra) return BindMatrix(schema, inputs, arguments, output);
        if (schema.Name == "_fused_moving_avg_obs_fq_helper_functional")
        {
            var observer = new MovingQuantization(FloatLiteral(arguments.Get("averaging_const")),
                checked((int)arguments.Integer("quant_min")), checked((int)arguments.Integer("quant_max")),
                checked((int)arguments.Integer("ch_axis")), arguments.Flag("per_row_fake_quant"),
                arguments.Flag("symmetric_quant"), output);
            return new(observer, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(observer, [.. inputs]));
        }
        if (IsAffineSimulation(schema)) return BindSimulation(schema, inputs, arguments, output);
        if (IsQuantizedTensor(schema)) return BindQuantizedTensor(schema, inputs, arguments);
        if (kind == Fourier) return BindFourier(schema, inputs, arguments);
        if (schema.Name == "_trilinear") return Trilinear(inputs, arguments);
        if (kind is OperationKind.Cast or OperationKind.CastLike)
            return ConvertType(schema, inputs, arguments, internalView);
        if (!internalView && MayAliasInput(schema)) throw Unsupported();
        if (kind == OperationKind.BitCast)
        {
            if (inputs.Count != 1 || inputs[0].Type is not (ScalarType.Float32 or ScalarType.Int32) ||
                arguments.Get("dtype") is not AtenType { Value: ScalarType.Float32 or ScalarType.Int32 } type)
                throw Unsupported();
            var reinterpret = new TensorBitCast(type.Value);
            return new(reinterpret, [0], [], RegionShapes.Infer(reinterpret, [inputs[0]]));
        }
        if (kind is ConstantOfShape or OperationKind.AxisRange or Shape or OneHot ||
            schema.Name is "reshape_as" or "view_as" or "expand_as")
            return Construct(schema, kind, inputs, arguments);
        if (kind is LinearSpace or LogSpace) return BindSampledAxis(schema, inputs, arguments);
        if (kind == Frexp)
        {
            if (inputs.Count != 1) throw Invalid();
            var split = new FloatDecomposition(output == 1, output == 1 && OperatingSystem.IsWindows());
            return new(split, [0], [], RegionShapes.Infer(split, [inputs[0]]));
        }
        if (kind == RepeatInterleave && schema.Overload != "self_int")
        {
            if (arguments.Get("output_size") is not AtenInteger length) throw Unsupported();
            var repeated = new TensorRepeats(length.Value, schema.Overload == "Tensor",
                (arguments.Get("dim") as AtenInteger)?.Value);
            return new(repeated, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(repeated, [..inputs]));
        }
        if (TensorSeries.Supports(kind)) return BindSeries(schema, kind, inputs, arguments);
        if (SpecialArithmetic.Supports(kind)) return BindSpecial(schema, kind, inputs, arguments);
        if (kind == ChunkConcat)
        {
            var chunk = new ChunkConcatenation(arguments.Integer("dim"), arguments.Integer("num_chunks"));
            return new(chunk, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(chunk, [.. inputs]));
        }
        if (kind is FlattenDense or CartesianProduct or BlockDiagonal)
        {
            var assembly = new SequenceAssembly(kind);
            return new(assembly, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(assembly, [.. inputs]));
        }
        if (RecurrentLayer.Supports(kind)) return BindRecurrent(schema, kind, inputs, arguments, output);
        if (IsBitwise(schema) && (inputs[0].Type != ScalarType.Bool || kind == BitShift))
            return BindBits(schema, kind, inputs, arguments);
        if (kind == OperationKind.EmbeddingBagGradient)
        {
            bool perSample = schema.Name == "_embedding_bag_per_sample_weights_backward";
            bool separateOffsets = schema.Name == "_embedding_bag_backward";
            if (inputs.Count != (separateOffsets ? 6 : 5) || arguments.Integer("mode") != (perSample ? 0 : 1) ||
                arguments.Flag("sparse") || arguments.Flag("scale_grad_by_freq") || arguments.Integer("padding_idx", -1) != -1)
                throw Unsupported();
            var reverseBag = new EmbeddingBagAdjoint(perSample ? null : arguments.Integer("num_weights"), separateOffsets);
            return new(reverseBag, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(reverseBag, [.. inputs]));
        }
        if (kind == OperationKind.EmbeddingBag)
        {
            // In the public overload a negative padding index denotes a real table row.
            // The low-level kernels instead use -1 as their "no padding" sentinel.
            bool padded = schema.Overload == "padding_idx" ? arguments.Get("padding_idx") is not AtenNone :
                arguments.Integer("padding_idx", -1) != -1;
            if (inputs.Count != 3 || arguments.Integer("mode") != 1 || arguments.Flag("sparse") ||
                arguments.Flag("scale_grad_by_freq") || padded)
                throw Unsupported();
            var meanBag = new EmbeddingBag(arguments.Flag("include_last_offset"), output);
            return new(meanBag, [0, 1, 2], [], RegionShapes.Infer(meanBag, [.. inputs]));
        }
        if (kind == PadSequence)
        {
            bool left = arguments.Get("padding_side") switch
            {
                null or AtenText { Value: "right" } => false,
                AtenText { Value: "left" } => true,
                _ => throw Invalid()
            };
            var sequences = new SequencePadding(arguments.Flag("batch_first"), left, arguments.Number("padding_value", 0));
            return new(sequences, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(sequences, [.. inputs]));
        }
        if (kind == TransformerEncoderLayer)
        {
            if (inputs.Count != 13 || arguments.Get("mask_type") is not (null or AtenNone))
                throw Unsupported();
            var encoder = new TransformerEncoder(arguments.Integer("embed_dim"), arguments.Integer("num_heads"),
                arguments.Flag("use_gelu"), arguments.Flag("norm_first"), (float)arguments.Number("eps", 0));
            return new(encoder, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(encoder, [.. inputs]));
        }
        if (kind == SelfAttention)
        {
            if (inputs.Count != 7 || arguments.Get("mask_type") is not (null or AtenNone) ||
                arguments.Get("need_weights") is AtenFlag { Value: false })
                throw Unsupported();
            var self = new ProjectedSelfAttention(arguments.Integer("embed_dim"), arguments.Integer("num_head"),
                arguments.Get("average_attn_weights") is not AtenFlag { Value: false });
            if (output == 1) self = self.Weights();
            return new(self, [0, 1, 2, 3, 4, 5, 6], [], RegionShapes.Infer(self, [.. inputs]));
        }
        if (kind == AttentionProjection)
        {
            var packed = new PackedAttentionProjection(arguments.Integer("num_heads"), output);
            return new(packed, [0, 1], [], RegionShapes.Infer(packed, [.. inputs]));
        }
        if (VectorMetric.Supports(kind))
            return BindMetric(kind, inputs, arguments, schema.Name == "_euclidean_dist");
        if (kind is WeightNormalization or WeightNormalizationGradient)
        {
            long axis = arguments.Integer("dim");
            if (axis != 0 && axis != inputs[0].Dimensions.Length - 1) throw Unsupported();
            var scaling = new WeightScaling(axis, output, kind == WeightNormalizationGradient);
            return new(scaling, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(scaling, [.. inputs]));
        }
        if (kind is BatchNormalization or BatchNormalizationGradient &&
            schema.Name.StartsWith("batch_norm_", StringComparison.Ordinal))
        {
            var mode = schema.Name switch
            {
                "batch_norm_stats" => BatchFunction.Statistics,
                "batch_norm_update_stats" => BatchFunction.Variance,
                "batch_norm_elemt" => BatchFunction.Apply,
                "batch_norm_gather_stats" => BatchFunction.Gather,
                "batch_norm_gather_stats_with_counts" => BatchFunction.GatherWeighted,
                "batch_norm_backward_reduce" when arguments.Flag("input_g") && arguments.Flag("weight_g") &&
                    arguments.Flag("bias_g") => BatchFunction.ReduceGradient,
                "batch_norm_backward_elemt" => BatchFunction.ApplyGradient,
                _ => throw Unsupported()
            };
            if (arguments.Integer("count") is < 0 or > 16777216) throw Invalid();
            var stage = new BatchStage(mode, output,
                mode is BatchFunction.Statistics or BatchFunction.Gather or BatchFunction.GatherWeighted
                    ? FloatLiteral(arguments.Get("eps")) : 0f, (int)arguments.Integer("count"));
            if (!stage.Accepts(inputs.Count)) throw Unsupported();
            return new(stage, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(stage, [.. inputs]));
        }
        if (schema.Name == "_native_batch_norm_legit_functional")
        {
            if (inputs.Count != 5 || !arguments.Flag("training")) throw Unsupported();
            var update = new BatchStatistics(false, output, FloatLiteral(arguments.Get("eps")),
                FloatLiteral(arguments.Get("momentum")));
            return new(update, [0, 1, 2, 3, 4], [], RegionShapes.Infer(update, [.. inputs]));
        }
        if (schema.Name is "native_batch_norm" or "_native_batch_norm_legit" or "native_batch_norm_backward")
        {
            bool reverse = kind == BatchNormalizationGradient;
            if (inputs.Count != (reverse ? 5 : 3) || !arguments.Flag(reverse ? "train" : "training") ||
                reverse && arguments.Get("output_mask") is not AtenIntegers { Values: [1, 1, 1] })
                throw Unsupported();
            // Momentum applies only to running buffers. The dispatcher disallows both.
            if (!reverse) _ = FloatLiteral(arguments.Get("momentum"));
            var batch = new BatchStatistics(reverse, output, FloatLiteral(arguments.Get("eps")));
            return new(batch, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(batch, [.. inputs]));
        }
        if (schema.Name is "native_group_norm" or "native_group_norm_backward")
        {
            bool reverse = kind == GroupNormalizationGradient;
            if (inputs.Count != (reverse ? 5 : 3) ||
                reverse && arguments.Get("output_mask") is not AtenIntegers { Values: [1, 1, 1] })
                throw Unsupported();
            var sample = inputs[reverse ? 1 : 0];
            var dimensions = sample.Dimensions;
            if (sample.Type != ScalarType.Float32 || dimensions.Length < 3 ||
                arguments.Integer("N") != dimensions[0] || arguments.Integer("C") != dimensions[1] ||
                arguments.Integer("HxW") != sample.Bytes / sizeof(float) / dimensions[0] / dimensions[1])
                throw Invalid();
            long groups = arguments.Integer("group");
            PortableOperation channel = reverse
                ? new GroupNormAdjoint(groups, output)
                : new ChannelNormalization(GroupNormalization, groups, FloatLiteral(arguments.Get("eps"))).Project(output);
            return new(channel, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(channel, [.. inputs]));
        }
        if (kind is LayerNormalizationGradient or RMSNormalizationGradient)
        {
            bool rms = kind == RMSNormalizationGradient;
            if (rms ? inputs.Count != 4 || arguments.Get("output_mask") is not AtenIntegers { Values: [1, 1] }
                    : inputs.Count != 6 || arguments.Get("output_mask") is not AtenIntegers { Values: [1, 1, 1] })
                throw Unsupported();
            var shape = arguments.Axes("normalized_shape");
            if (!shape.AsSpan().SequenceEqual(inputs[rms ? 3 : 4].Dimensions.AsSpan())) throw Invalid();
            var gradient = new LayerNormAdjoint(shape.Length, output, rms);
            return new(gradient, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(gradient, [.. inputs]));
        }
        if (kind == Quantile) return BindQuantile(schema, inputs, arguments);
        if (kind == SearchSorted) return BindInsertion(schema, inputs, arguments);
        if (kind == IsIn) return BindMembership(schema, inputs, arguments);
        if (MaskedNormalization.Supports(kind))
        {
            if (arguments.Get("dim") is not AtenInteger axis ||
                kind == MaskedSoftmax && arguments.Get("mask_type") is not AtenInteger { Value: 2 })
                throw Unsupported();
            var normalization = new MaskedNormalization(kind, axis.Value);
            return new(normalization, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(normalization, [.. inputs]));
        }
        if (kind is SoftmaxCrossEntropyLoss or NegativeLogLikelihoodLoss or NegativeLogLikelihoodGradient)
            return BindClassification(schema, kind, inputs, arguments, output);
        if (kind == OperationKind.OrthogonalPolynomial) return AtenPolynomials.Bind(schema, inputs, arguments);
        if (kind == ScatterElements) return Scatter(schema, inputs, arguments);
        if (kind == Extrema)
        {
            long? axis = arguments.Get("dim") is AtenInteger d ? d.Value : null;
            if (inputs[0].Dimensions.IsEmpty && axis is 0 or -1) axis = null;
            bool both = schema.Name is "aminmax" or "_aminmax";
            bool minimum = both ? output == 0 : schema.Name == "min";
            var value = new ExtremumValue(minimum, axis, arguments.Flag("keepdim"), both);
            PortableOperation projection = both || output == 0 ? value : value.Positions;
            return new(projection, [0], [], RegionShapes.Infer(projection, [inputs[0]]));
        }
        if (kind == TopK)
        {
            var shape = inputs[0].Dimensions;
            long axis = schema.Name == "msort" ? 0 : arguments.Integer("dim", -1);
            if (axis < -shape.Length || axis >= shape.Length) throw Invalid();
            long size = shape[(int)(axis < 0 ? axis + shape.Length : axis)];
            long count = arguments.Integer("k", size);
            if (count < 1 || count > size || count > int.MaxValue) throw Invalid();
            bool largest = schema.Name == "topk"
                ? arguments.Get("largest") is not AtenFlag { Value: false }
                : arguments.Flag("descending");
            var selection = new RankedSelection(axis, (int)count, largest,
                arguments.Get("sorted") is not AtenFlag { Value: false }, nanHigh: true,
                indices: output == 1 || schema.Name == "argsort");
            return new(selection, [0], [], RegionShapes.Infer(selection, [inputs[0]]));
        }
        if (arguments.Get("rounding_mode") is AtenText rounding)
            kind = (kind, rounding.Value) switch
            {
                (Div, "floor") => FloorDivide,
                (Div, "trunc") => TruncateDivide,
                _ => throw Unsupported()
            };
        if (kind == TensorClamp && inputs.Count != 3) throw Unsupported();
        if (kind is Add or Sub or AddRelu && arguments.Number("alpha", 1) != 1 || arguments.Integer("decimals") != 0 ||
            arguments.Flag("half_to_float") ||
            schema.Name is "positive" or "real" or "conj" or "conj_physical" or "_conj_physical" &&
                inputs[0].Type != ScalarType.Float32 ||
            schema.Name == "softplus" && (arguments.Number("beta", 1) != 1 || arguments.Number("threshold", 20) != 20))
            throw Unsupported();

        var constants = new List<AtenLiteral>();
        var indices = Enumerable.Range(0, inputs.Count).ToList();
        if (schema.Name is "exp2" or "special_exp2")
        {
            indices.Insert(0, inputs.Count);
            constants.Add(new(ScalarType.Float32, BitConverter.GetBytes(2f)));
        }
        if (schema.Name is "addmm" or "_addmm_activation" || kind is >= AddOuterProduct and <= AddBatchSum)
            indices = [1, 2, 0];
        if (kind == OperationKind.Clip)
        {
            if (schema.Name == "_saturate_weight_to_fp16" &&
                (inputs.Count != 1 || inputs[0].Type != ScalarType.Float32 || inputs[0].Dimensions.Length != 2))
                throw Unsupported();
            (float low, float high) = schema.Name switch
            {
                "_saturate_weight_to_fp16" => ((float)Half.MinValue, (float)Half.MaxValue),
                "relu6" => (0f, 6f),
                "hardtanh" => (FloatLiteral(arguments.Get("min_val") ?? new AtenInteger("min_val", -1)),
                    FloatLiteral(arguments.Get("max_val") ?? new AtenInteger("max_val", 1))),
                _ => (FloatLiteral(arguments.Get("min")), FloatLiteral(arguments.Get("max")))
            };
            if (low > high) throw Unsupported();
            constants.Add(new(ScalarType.Float32, BitConverter.GetBytes(low)));
            constants.Add(new(ScalarType.Float32, BitConverter.GetBytes(high)));
            indices.Add(inputs.Count);
            indices.Add(inputs.Count + 1);
        }
        foreach (var attr in schema.Attributes.OrderBy(a => a.Position))
        {
            if (attr.Name is not ("other" or "self" or "exponent") &&
                !(kind == Lerp && attr.Name == "weight") &&
                !(kind is Max or Min && attr.Name is "min" or "max")) continue;
            int position = attr.Position ?? throw Invalid();
            if (position < 0 || position > indices.Count) throw Invalid();
            indices.Insert(position, inputs.Count + constants.Count);
            constants.Add(Literal(arguments.Get(attr.Name)));
        }
        if (schema.Name == "where" && schema.Overload == "Scalar" &&
            arguments.Get("self") is AtenInteger && arguments.Get("other") is AtenInteger) throw Unsupported();
        if (schema.Name == "masked_fill")
        {
            if (inputs[1].Type != ScalarType.Bool) throw Invalid();
            if (schema.Overload == "Scalar") constants.Add(Literal(arguments.Get("value")));
            else if (!inputs[2].Dimensions.IsEmpty) throw Unsupported();
            // ATen takes the input first. Where takes mask, replacement, original input.
            indices = [1, 2, 0];
        }
        if (kind == ExpandLike)
        {
            if (arguments.Flag("non_blocking") || arguments.Flag("pin_memory") ||
                arguments.Get("layout") is not (null or AtenNone) ||
                arguments.Get("device") is not (null or AtenNone) ||
                arguments.Get("memory_format") is not (null or AtenNone)) throw Unsupported();
            if (inputs.Count == 1)
            {
                var fill = schema.Name switch
                {
                    "zero" or "zeros_like" => new AtenInteger("value", 0),
                    "ones_like" => new AtenInteger("value", 1),
                    "fill" => arguments.Get("value"),
                    "full_like" => arguments.Get("fill_value"),
                    _ => throw Unsupported()
                };
                indices.Add(1);
                constants.Add(Literal(fill));
            }
            else if (schema.Name == "fill" && !inputs[1].Dimensions.IsEmpty) throw Unsupported();
        }
        if (schema.Name == "square") indices.Add(0);
        if (schema.Name == "rsub") indices.Reverse();
        var operands = indices.Select(i => i < inputs.Count ? inputs[i] :
            new TensorSpec(constants[i - inputs.Count].Type, [])).ToArray();
        int rank = inputs[0].Dimensions.Length;
        PortableOperation operation = kind switch
        {
            LogSigmoid when output == 1 => new TensorOperation(LogSigmoidBuffer),
            PReluGradient => new TensorOperation(output == 0 ? PReluGradient : PReluSlopeGradient),
            BinaryProbabilityLoss or BinaryProbabilityGradient =>
                new ProbabilityLoss(kind, ReductionMode(arguments), operands.Length == (kind == BinaryProbabilityGradient ? 4 : 3)),
            OperationKind.InactiveDropout when output == 1 && arguments.Get("train") is AtenFlag { Value: false } &&
                arguments.Number("p", double.NaN) is >= 0 and <= 1 => new DenseFill(inputs[0].Dimensions.AsSpan(), true),
            >= ThresholdGradient and <= TanhGeluGradient => Derivative(kind, arguments),
            Conv or ConvTranspose => ConvolutionCall(schema, inputs, arguments),
            IsInf when schema.Name == "isposinf" => new SignedInfinity(true),
            IsInf when schema.Name == "isneginf" => new SignedInfinity(false),
            AddCMul or AddCDiv => new ScaledAddition(kind, FloatLiteral(arguments.Get("value") ??
                new AtenInteger("value", 1))),
            Logit => arguments.Get("eps") switch
            {
                null or AtenNone => new LogOdds(),
                var eps when arguments.Number("eps", 0) is >= 0 and <= .5 => new LogOdds(FloatLiteral(eps)),
                _ => throw Unsupported()
            },
            OrderStatistics => new OrderStatistic(arguments.Integer("dim", -1),
                schema.Name == "kthvalue" ? arguments.Integer("k") : null, arguments.Flag("keepdim"),
                schema.Name == "nanmedian", output == 1, mode: schema.Name == "mode"),
            CumulativeExtrema => new CumulativeExtremum(arguments.Integer("dim"), schema.Name == "cummin", output == 1),
            MaxUnpool => UnpoolCall(schema.Name, arguments),
            IndexedMaxPoolGradient => IndexedPoolReverse(schema.Name, inputs, arguments),
            IndexedMaxPool => IndexedPoolCall(schema.Name, inputs[0], arguments, output == 1),
            FractionalPool => FractionalPoolCall(schema.Name, arguments, output == 1),
            GlobalAveragePool or AveragePool or MaxPool => PoolCall(schema, kind, inputs[0], arguments),
            AveragePoolGradient => PoolCall(schema, kind, inputs[1], arguments),
            ActivatedGemm => new ActivatedProduct(arguments.Flag("use_gelu"),
                FloatLiteral(arguments.Get("alpha") ?? new AtenInteger("alpha", 1)),
                FloatLiteral(arguments.Get("beta") ?? new AtenInteger("beta", 1))),
            OperationKind.Gemm when schema.Name == "linear" && (inputs.Count == 2 || inputs[2].Dimensions.Length == 1) =>
                new Gemm(false, true, inputs.Count == 3),
            OperationKind.Gemm when schema.Name == "addmm" && arguments.Number("alpha", 1) == 1 && arguments.Number("beta", 1) == 1 =>
                new Gemm(false, false, true),
            OperationKind.Gemm => throw Unsupported(),
            Threshold => new ValueThreshold(FloatLiteral(arguments.Get("threshold")), FloatLiteral(arguments.Get("value"))),
            ReplaceNonFinite => ReplaceValues(arguments),
            >= BinaryLogitsLoss and <= TripletMarginLoss => Objective(kind, arguments),
            >= AbsoluteLoss and <= SmoothL1LossGradient => Loss(kind, arguments),
            OuterProduct => new AffineProduct(kind),
            >= AddOuterProduct and <= AddBatchSum => new AffineProduct(kind,
                FloatLiteral(arguments.Get("alpha") ?? new AtenInteger("alpha", 1)),
                FloatLiteral(arguments.Get("beta") ?? new AtenInteger("beta", 1))),
            OperationKind.Gelu => arguments.Get("approximate") switch
            {
                null or AtenText { Value: "none" } => new Gelu(),
                AtenText { Value: "tanh" } => new Gelu(true),
                _ => throw Unsupported()
            },
            OperationKind.Swish => new Swish(),
            LayerNormalization or RMSNormalization or BatchNormalization => NormCall(kind, inputs, arguments).Project(output),
            GroupNormalization or InstanceNormalization => ChannelCall(kind, inputs, arguments),
            OperationKind.Attention => AttentionCall(inputs, arguments, schema.Name, output),
            Reshape or Squeeze or Unsqueeze or Expand => ShapeCall(schema, kind, inputs[0], arguments),
            Tile or RepeatInterleave => RepeatCall(schema.Name, inputs[0], arguments),
            // The CPU ATen implementation accumulates FP32 into a double before
            // rounding each visible prefix. Never substitute an FP32 scan here.
            Trilu => new Triangle(schema.Name == "triu", arguments.Integer("diagonal", 0)),
            OperationKind.MatrixPower when arguments.Get("n") is AtenInteger n && n.Value is >= 0 and <= int.MaxValue =>
                new MatrixPower(n.Value),
            OperationKind.MatrixPower => throw Unsupported(),
            FakeQuantize => new FakeQuantization(FloatLiteral(arguments.Get("scale")), arguments.Integer("zero_point"),
                arguments.Integer("quant_min"), arguments.Integer("quant_max")),
            FakeQuantizeGradient => new QuantizationGradient(),
            OperationKind.ColumnNorm => ColumnReduction(arguments),
            OperationKind.SliceRenorm when arguments.Number("p", 0) == 2 =>
                new SliceRenorm(arguments.Integer("dim"), FloatLiteral(arguments.Get("maxnorm"))),
            OperationKind.SliceRenorm => throw Unsupported(),
            Vandermonde when rank > 0 && (schema.Name != "vander" || rank == 1) =>
                new PowerBasis(arguments.Integer("N", inputs[0].Dimensions[^1]),
                    schema.Name == "linalg_vander" || arguments.Flag("increasing")),
            Vandermonde => throw Unsupported(),
            CrossProduct or KroneckerProduct or BilinearProduct or MultiDot => DenseCall(schema.Name, kind, inputs, arguments),
            Einsum when schema.Name == "tensordot" => TensorDot(inputs, arguments),
            Einsum when inputs.Count is >= 2 and <= 64 && arguments.Get("equation") is AtenText text &&
                (arguments.Get("path") is null or AtenNone || inputs.Count == 2 &&
                 arguments.Get("path") is AtenIntegers { Values: [0, 1] }) =>
                new EinsteinSum(new EinsteinEquation(text.Value)
                    .Resolve(inputs.Select(i => i.Dimensions.ToArray()).ToArray(), torch: true).Canonical),
            Einsum => throw Unsupported(),
            CumSum when inputs[0].Type == ScalarType.Float32 =>
                new CumulativeSum(arguments.Integer("dim"), wide: true),
            CumProd when inputs[0].Type == ScalarType.Float32 =>
                new CumulativeProduct(arguments.Integer("dim"), wide: true),
            CumSum or CumProd => throw Unsupported(),
            Gather or GatherElements => GatherCall(schema, kind, inputs, arguments),
            GatherGradient or GatherElementsGradient => GatherBackward(schema.Name, inputs, arguments),
            Slice => SliceCall(schema.Name, inputs[0], arguments),
            SliceScatter or SliceGradient => SliceUpdateCall(schema.Name, kind == SliceGradient, inputs[0], arguments),
            DepthToSpace => Rearrange(kind, arguments.Integer("upscale_factor")),
            SpaceToDepth => Rearrange(kind, arguments.Integer("downscale_factor")),
            ChannelShuffle => Rearrange(kind, arguments.Integer("groups")),
            OperationKind.PaddingGradient => new PaddingGradient(PaddingCall(schema.Name[..^"_backward".Length], rank, arguments),
                arguments.Axes("padding").Length / 2),
            Pad => PaddingCall(schema.Name, rank, arguments),
            Resize => ResizeCall(schema, inputs[0], arguments),
            OperationKind.AffineGrid => new InfiniteGPU.Compute.Operators.AffineGrid(arguments.Axes("size"), arguments.Flag("align_corners")),
            GridSample when schema.Name is "grid_sampler_2d" or "_grid_sampler_2d_cpu_fallback" && rank != 4 ||
                schema.Name == "grid_sampler_3d" && rank != 5 => throw Invalid(),
            GridSample when arguments.Integer("interpolation_mode") is >= 0 and <= 2 &&
                arguments.Integer("padding_mode") is >= 0 and <= 2 =>
                new GridSampling(rank, (GridInterpolation)arguments.Integer("interpolation_mode"),
                    (GridPadding)arguments.Integer("padding_mode"), arguments.Flag("align_corners"),
                    reflectBeforeRounding: true),
            GridSample => throw Unsupported(),
            GridSampleGradient when rank == (schema.Name == "grid_sampler_3d_backward" ? 5 : 4) &&
                arguments.Integer("interpolation_mode") is 0 or 1 && arguments.Integer("padding_mode") is 0 or 1 &&
                (schema.Name == "_grid_sampler_2d_cpu_fallback_backward" ||
                 arguments.Get("output_mask") is AtenIntegers { Values: [1, 1] }) =>
                new GridAdjoint(new GridSampling(rank, (GridInterpolation)arguments.Integer("interpolation_mode"),
                    (GridPadding)arguments.Integer("padding_mode"), arguments.Flag("align_corners")), output == 1),
            GridSampleGradient => throw Unsupported(),
            AffineGridGradient => new GridAdjoint(new InfiniteGPU.Compute.Operators.AffineGrid(
                arguments.Axes("size").AsSpan(), arguments.Flag("align_corners"))),
            ResizeGradient => ResizeGradientCall(schema, arguments),
            OperationKind.Clip => new Clip(true, true),
            PRelu => ParametricRelu(schema, inputs),
            >= Elu and <= Shrink => Activation(schema, kind, arguments),
            OperationKind.Transpose => Reorder(schema, rank, arguments),
            Flatten => FlattenCall(inputs[0], arguments),
            OperationKind.Stack => new AxisOperation(kind, arguments.Integer("dim")),
            OperationKind.Roll => new TensorRoll(arguments.Axes("shifts"), arguments.Axes("dims")),
            OperationKind.Rot90 => arguments.Get("dims") switch
            {
                null => new QuarterTurn(arguments.Integer("k", 1), 0, 1),
                AtenIntegers { Values: [var first, var second] } =>
                    new QuarterTurn(arguments.Integer("k", 1), first, second),
                _ => throw Invalid()
            },
            Concat => Concatenate(schema, rank, arguments),
            SoftmaxGradient or LogSoftmaxGradient when
                arguments.Get("input_dtype") is AtenType { Value: ScalarType.Float32 } =>
                new AxisOperation(kind, arguments.Integer("dim")),
            Im2Col or Col2Im when arguments.Axes("padding").Length == 2 =>
                new ImageColumns(kind, arguments.Axes("kernel_size"), arguments.Axes("stride"),
                    arguments.Axes("dilation"), arguments.Axes("padding"), arguments.Axes("output_size")),
            Im2Col or Col2Im => throw Invalid(),
            OperationKind.SlidingWindow => new SlidingWindow(arguments.Integer("dimension"),
                arguments.Integer("size"), arguments.Integer("step")),
            WindowGradient when arguments.Axes("input_sizes").Length > 0 =>
                new SlidingWindow(arguments.Integer("dim"), arguments.Integer("size"),
                    arguments.Integer("step"), arguments.Axes("input_sizes")),
            WindowGradient => throw Invalid(),
            Diagonal when schema.Name == "diag" && rank is 1 or 2 =>
                new MatrixDiagonal(rank == 1 ? DiagonalEmbedding : Diagonal, arguments.Integer("diagonal")),
            Diagonal when schema.Name == "diag" => throw Invalid(),
            DiagonalEmbedding when schema.Name == "diagflat" =>
                new MatrixDiagonal(kind, arguments.Integer("offset"), flattenInput: true),
            Trace => new MatrixDiagonal(kind),
            TraceGradient => new MatrixDiagonal(kind, matrixShape: arguments.Axes("sizes")),
            DiagonalEmbedding when schema.Name == "diagonal_backward" && arguments.Axes("input_sizes").Length < 2 =>
                throw Invalid(),
            Diagonal or DiagonalScatter or DiagonalEmbedding => new MatrixDiagonal(kind, arguments.Integer("offset"),
                arguments.Integer("dim1", schema.Name is "linalg_diagonal" or "diag_embed" ? -2 : 0),
                arguments.Integer("dim2", schema.Name is "linalg_diagonal" or "diag_embed" ? -1 : 1),
                arguments.Axes("input_sizes")),
            OperationKind.InactiveDropout when arguments.Get("train") is AtenFlag { Value: false } =>
                new InactiveDropout(arguments.Number("p", double.NaN)),
            OperationKind.InactiveDropout => throw Unsupported(),
            Glu or GluGradient or GluTangent or GluGradientTangent =>
                new GatedLinearUnit(kind, arguments.Integer("dim", -1)),
            RReluGradient => RectifierGradient(arguments),
            Softmax or LogSoftmax => new AxisOperation(kind, arguments.Integer("dim")),
            ArgMax or ArgMin => new IndexReduction(kind, arguments.Get("dim") is AtenInteger dim
                ? rank == 0 && dim.Value is -1 or 0 ? null : dim.Value : null, arguments.Flag("keepdim"), preferNaN: true),
            >= ReduceSum and <= ReduceSumSquare => ReduceCall(schema, kind, rank, arguments),
            ReduceAll or ReduceAny or NaNSum or NaNMean or StandardDeviation or Variance =>
                StatisticsCall(schema, kind, inputs[0], arguments, output),
            MatMul => MatrixCall(schema, operands, arguments),
            _ => new TensorOperation(kind)
        };
        var result = RegionShapes.Infer(operation, operands);
        return new(operation, indices.ToArray(), constants.ToArray(), result);
    }

    private static ActivationGradient RectifierGradient(AtenArguments args)
    {
        double lower = args.Number("lower", double.NaN), upper = args.Number("upper", double.NaN);
        if (!double.IsFinite(lower) || !double.IsFinite(upper) || lower > upper) throw Invalid();
        if (args.Flag("training")) return new(RReluGradient);
        double mid = (lower + upper) * .5;
        if (!float.IsFinite((float)mid) || args.Flag("self_is_result") && mid < 0) throw Unsupported();
        return new(RReluGradient, (float)mid);
    }

    private static Attention AttentionCall(IReadOnlyList<TensorSpec> inputs, AtenArguments arguments, string name, int output)
    {
        if (inputs.Count is not (3 or 4) || arguments.Number("dropout_p", 0) != 0 ||
            inputs[0].Dimensions.Length != 4 || inputs[1].Dimensions.Length != 4 ||
            !arguments.Flag("enable_gqa") && inputs[0].Dimensions[1] != inputs[1].Dimensions[1] &&
                inputs[1].Dimensions[1] != 1) throw Unsupported();
        bool causal = arguments.Flag("is_causal");
        if (causal && inputs.Count == 4) throw Unsupported();
        // The raw math entry point expects the additive bias prepared by
        // scaled_dot_product_attention. Do not silently reinterpret other masks.
        if (name is "_scaled_dot_product_attention_math" or "_scaled_dot_product_attention_math_for_mps" && inputs.Count == 4 && inputs[3].Type != ScalarType.Float32)
            throw Unsupported();
        var attention = new Attention(causal, name == "_triton_scaled_dot_attention" ? 1f :
            arguments.Get("scale") is null or AtenNone
            ? null : FloatLiteral(arguments.Get("scale")), inputs.Count == 4);
        return output == 1 ? attention.Weights() : attention;
    }

    private static SampleLoss Objective(OperationKind kind, AtenArguments args)
    {
        var reduction = ReductionMode(args);
        return kind switch
        {
            HingeEmbeddingLoss => new(kind, reduction, (float)args.Number("margin", 1)),
            CosineEmbeddingLoss or MarginRankingLoss => new(kind, reduction, (float)args.Number("margin", 0)),
            KullbackLeiblerLoss => new(kind, reduction, logTarget: args.Flag("log_target")),
            PoissonLoss => new(kind, reduction, epsilon: (float)args.Number("eps", 1e-8),
                logInput: args.Flag("log_input"), full: args.Flag("full")),
            TripletMarginLoss when args.Number("p", 2) != 2 => throw Unsupported(),
            TripletMarginLoss => new(kind, reduction, (float)args.Number("margin", 1),
                (float)args.Number("eps", 1e-6), swap: args.Flag("swap")),
            _ => new(kind, reduction)
        };
    }

    private static LossReduction ReductionMode(AtenArguments arguments) =>
        arguments.Integer("reduction", 1) switch
        {
            0 => LossReduction.None,
            1 => LossReduction.Mean,
            2 => LossReduction.Sum,
            _ => throw Unsupported()
        };

    private static RegressionLoss Loss(OperationKind kind, AtenArguments arguments)
    {
        return new(kind, ReductionMode(arguments), FloatLiteral(arguments.Get("delta") ?? arguments.Get("beta") ??
            new AtenInteger("transition", 1)));
    }

    private static NonFiniteReplacement ReplaceValues(AtenArguments arguments)
    {
        return new(Value("nan", 0), Value("posinf", float.MaxValue), Value("neginf", float.MinValue));

        float Value(string name, float fallback) => arguments.Get(name) switch
        {
            null or AtenNone => fallback,
            var argument => FloatLiteral(argument)
        };
    }

    private static ActivationOperation Activation(LibrarySchema schema, OperationKind kind, AtenArguments args)
    {
        return kind switch
        {
            HardSigmoid => new(kind, 1f / 6f, .5f),
            HardSwish or Selu or Mish => new(kind),
            Elu when args.Number("scale", 1) == 1 && args.Number("input_scale", 1) == 1 =>
                new(kind, Coefficient("alpha", 1)),
            Celu => new(kind, Coefficient("alpha", 1)),
            LeakyRelu when schema.Name is "rrelu" or "rrelu_with_noise_functional" => RandomizedRelu(),
            LeakyRelu => new(kind, Coefficient("negative_slope", .01)),
            Shrink => new(kind, Coefficient("lambd", .5), schema.Name == "softshrink" ? Coefficient("lambd", .5) : 0f),
            _ => throw Unsupported()
        };

        ActivationOperation RandomizedRelu()
        {
            double lower = args.Number("lower", 1d / 8);
            double upper = args.Number("upper", 1d / 3);
            if (args.Flag("training") || lower > upper) throw Unsupported();
            return new(LeakyRelu, (float)((lower + upper) / 2));
        }

        float Coefficient(string name, double fallback)
        {
            var value = args.Number(name, fallback);
            float coefficient = (float)value;
            if (!float.IsFinite(coefficient) || coefficient == 0 && value != 0) throw Unsupported();
            return coefficient;
        }
    }

    // At this boundary all operands have already been checked as strided CPU data.
    // Some ATen signatures omit the read-only alias even when they can return self.
    public static bool IsHostTransfer(LibrarySchema schema) => (schema.Name, schema.Overload) is
        ("cpu" or "data" or "detach" or "lift" or "lift_fresh" or "_lazy_clone" or
            "_autocast_to_full_precision" or "as_tensor", "") or
        ("to", "device" or "prim_Device" or "prim_dtype" or "prim_other");

    private static AtenBinding ConvertType(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments, bool internalView)
    {
        if (arguments.Flag("non_blocking") || arguments.Flag("pin_memory")) throw Unsupported();
        ScalarType? target = schema.Name switch
        {
            "_cast_Float" => ScalarType.Float32,
            "_cast_Long" => ScalarType.Int64,
            "type_as" or "to" when inputs.Count == 2 => null,
            _ => arguments.Get("dtype") is AtenType type ? type.Value : inputs[0].Type
        };
        if (target == ScalarType.Complex64) throw Unsupported();
        var operation = new TensorConversion(target);
        var result = RegionShapes.Infer(operation, [.. inputs]);
        // A no-op .to() or type_as() can return the caller's storage. Only an internal
        // view, a forced copy or an actual conversion may cross this binding.
        if (!internalView && result.Type == inputs[0].Type && !arguments.Flag("copy") && MayAliasInput(schema))
            throw Unsupported();
        return new(operation, target == null ? [0, 1] : [0], [], result);
    }

    private static AtenLiteral Literal(AtenArgument? scalar)
    {
        if (scalar is AtenFlag b) return new(ScalarType.Bool, [b.Value ? (byte)1 : (byte)0]);
        return new(ScalarType.Float32, BitConverter.GetBytes(FloatLiteral(scalar)));
    }

    public static float FloatLiteral(AtenArgument? scalar)
    {
        double value = scalar switch
        {
            AtenInteger { Value: >= -16777216 and <= 16777216 } i => i.Value,
            AtenNumber n => n.Value,
            _ => throw Unsupported()
        };
        float fp32 = (float)value;
        if (!float.IsFinite(fp32) || fp32 == 0 && value != 0) throw Unsupported();
        return fp32;
    }

    private static InvalidDataException Invalid() => new("Invalid ATen arguments, types or dimensions.");
    private static NotSupportedException Unsupported() => new("ATen semantics are not supported for this call.");
}
