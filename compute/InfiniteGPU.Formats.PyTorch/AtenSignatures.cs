using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static readonly FrozenDictionary<(string Name, string Overload), OperationKind> Operations = Index();

    // Register the trusted function identities without loading 3,835 schemas into each interpreter.
    public static IEnumerable<(string Name, string Overload)> Signatures => Operations.Keys;

    private static FrozenDictionary<(string, string), OperationKind> Index()
    {
        var entries = new Dictionary<(string, string), OperationKind>();
        Register(null, ["abs", "absolute", "acos", "arccos", "acosh", "arccosh", "asin", "arcsin", "asinh",
            "arcsinh", "atan", "arctan", "atanh", "arctanh", "ceil", "cos", "cosh", "erf", "exp", "floor",
            "log", "neg", "negative", "reciprocal", "relu", "round", "sigmoid", "sign", "sin", "sinh",
            "sqrt", "tan", "tanh", "logical_not", "isnan", "maximum", "minimum", "logical_and",
            "logical_or", "logical_xor"]);
        Register(null, ["special_modified_bessel_k0", "special_modified_bessel_k1",
            "special_scaled_modified_bessel_k0", "special_scaled_modified_bessel_k1"]);
        Register(null, ["i0", "special_i0", "special_i1", "special_i0e", "special_i1e",
            "special_modified_bessel_i0", "special_modified_bessel_i1"]);
        Register(null, ["erfinv", "special_erfinv", "special_ndtri", "special_entr"]);
        Register(Erf, ["special_erf"]);
        Register(null, ["erfc", "special_erfc", "special_erfcx", "special_ndtr", "special_log_ndtr"]);
        Register(null, ["rsqrt", "log2", "log10", "trunc", "frac"]);
        Register(null, ["addcmul", "addcdiv"]);
        Register(null, ["lerp"], "Scalar", "Tensor");
        Register(null, ["deg2rad", "rad2deg", "log_sigmoid", "sinc", "special_sinc", "logit",
            "special_logit", "expm1", "special_expm1", "log1p", "special_log1p"]);
        Register(null, ["xlogy"], "Tensor", "Scalar_Self", "Scalar_Other");
        Register(null, ["special_xlogy", "special_xlog1py"], "", "self_scalar", "other_scalar");
        Register(Sigmoid, ["special_expit"]);
        Register(Sign, ["sgn"]);
        Register(Neg, ["_neg_view", "_neg_view_copy"]);
        Register(Shape, ["_shape_as_tensor"]);
        Register(OperationKind.AxisRange, ["_dim_arange"]);
        Register(OneHot, ["one_hot"]);
        Register(ConstantOfShape, ["_make_dep_token"]);
        Register(ConstantOfShape, ["_efficientzerotensor"], "", "out");
        Register(ConstantOfShape, ["empty"], "memory_format", "out");
        Register(ConstantOfShape, ["empty_like", "new_empty", "empty_permuted", "empty_strided",
            "new_empty_strided"], "", "out");
        Register(ConstantOfShape, ["new_ones", "new_zeros", "new_full"]);
        Register(ConstantOfShape, ["ones", "zeros", "full"], "", "names");
        Register(ConstantOfShape, ["tensor", "as_tensor"], "bool", "float", "int", "complex");
        Register(ConstantOfShape, ["scalar_tensor"]);
        Register(OperationKind.Constant, ["_list_to_tensor", "tensor"]);
        Register(OperationKind.Constant, ["as_tensor"], "list");
        Register(OperationKind.Range, ["arange"], "", "start", "start_step");
        Register(OperationKind.Range, ["range"], "", "step");
        Register(OperationKind.HannWindow, ["hann_window"], "", "periodic");
        Register(OperationKind.HammingWindow, ["hamming_window"], "", "periodic", "periodic_alpha", "periodic_alpha_beta");
        Register(OperationKind.BlackmanWindow, ["blackman_window"], "", "periodic");
        Register(OperationKind.BartlettWindow, ["bartlett_window"], "", "periodic");
        Register(OperationKind.KaiserWindow, ["kaiser_window"], "", "periodic", "beta");
        Register(EyeLike, ["eye"], "", "m");
        Register(Softplus, ["softplus"]);
        Register(Pow, ["exp2", "special_exp2"]);
        var polynomials = AtenPolynomials.Families.Keys.ToArray();
        Register(OperationKind.OrthogonalPolynomial, polynomials, "", "n_scalar", "x_scalar");
        WithOutput("out", polynomials);
        WithOutput("n_scalar_out", polynomials);
        WithOutput("x_scalar_out", polynomials);
        Register(ActivatedGemm, ["_addmm_activation"]);
        Register(MatMul, ["mm", "bmm"], "dtype", "dtype_out");
        Register(OperationKind.Gemm, ["addmm"], "dtype", "dtype_out");
        Register(AddBatchProduct, ["baddbmm"], "dtype", "dtype_out");
        Register(OperationKind.Gemm, ["linear", "addmm"]);
        Register(OuterProduct, ["outer", "ger"]);
        Register(AddOuterProduct, ["addr"]);
        Register(AddMatrixVector, ["addmv"]);
        Register(AddBatchProduct, ["baddbmm"]);
        Register(AddBatchSum, ["addbmm"]);
        Register(OperationKind.Gelu, ["gelu"]);
        Register(OperationKind.Swish, ["silu"]);
        Register(null, ["threshold_backward", "leaky_relu_backward", "hardtanh_backward", "hardsigmoid_backward",
            "hardswish_backward", "hardshrink_backward", "softshrink_backward", "sigmoid_backward",
            "tanh_backward", "silu_backward", "softplus_backward", "mish_backward", "elu_backward", "gelu_backward"]);
        Register(LayerNormalization, ["layer_norm", "native_layer_norm"]);
        Register(LayerNormalizationGradient, ["native_layer_norm_backward"]);
        Register(AttentionProjection, ["_transform_bias_rescale_qkv"]);
        Register(SelfAttention, ["_native_multi_head_attention"]);
        Register(SelfAttention, ["_triton_multi_head_attention"], "", "out");
        Register(PadSequence, ["pad_sequence"]);
        Register(TransformerEncoderLayer, ["_transformer_encoder_layer_fwd"]);
        WithOutput("out", ["_transformer_encoder_layer_fwd"]);
        Register(RMSNormalization, ["rms_norm", "_fused_rms_norm"]);
        Register(RMSNormalizationGradient, ["_fused_rms_norm_backward"]);
        Register(BatchNormalization, ["batch_norm"]);
        Register(GroupNormalization, ["group_norm", "native_group_norm"]);
        Register(BatchNormalization, ["_batch_norm_impl_index", "_batch_norm_with_update_functional"]);
        Register(BatchNormalization, ["_batch_norm_no_update", "_batch_norm_with_update",
            "_native_batch_norm_legit", "_native_batch_norm_legit_no_training",
            "cudnn_batch_norm", "miopen_batch_norm"], "", "out");
        Register(BatchNormalizationGradient, ["batch_norm_backward", "_batch_norm_impl_index_backward"]);
        Register(BatchNormalizationGradient, ["cudnn_batch_norm_backward", "miopen_batch_norm_backward"], "", "out");
        Register(BatchNormalization, ["native_batch_norm", "_native_batch_norm_legit_functional"]);
        Register(BatchNormalization, ["_native_batch_norm_legit"], "no_stats");
        Register(BatchNormalization, ["batch_norm_stats", "batch_norm_update_stats", "batch_norm_gather_stats",
            "batch_norm_gather_stats_with_counts"]);
        Register(BatchNormalization, ["batch_norm_elemt"], "", "out");
        Register(BatchNormalizationGradient, ["batch_norm_backward_reduce"]);
        Register(BatchNormalizationGradient, ["batch_norm_backward_elemt"], "", "out");
        Register(BatchNormalizationGradient, ["native_batch_norm_backward"]);
        Register(GroupNormalizationGradient, ["native_group_norm_backward"]);
        Register(InstanceNormalization, ["instance_norm"]);
        Register(CellUpdate, ["_thnn_fused_gru_cell", "_thnn_fused_lstm_cell"]);
        Register(CellAdjoint, ["_thnn_fused_gru_cell_backward", "_thnn_fused_lstm_cell_backward_impl"]);
        Register(CellAdjoint, ["_thnn_fused_lstm_cell_backward", "_thnn_differentiable_gru_cell_backward",
            "_thnn_differentiable_lstm_cell_backward"]);
        Register(OperationKind.Attention, ["scaled_dot_product_attention", "_scaled_dot_product_attention_math",
            "_scaled_dot_product_flash_attention_for_cpu", "_scaled_dot_product_flash_attention_for_cpu_backward"]);
        Register(OperationKind.Attention, ["_triton_scaled_dot_attention"], "", "out");
        Register(OperationKind.Attention, [
            "_cudnn_attention_backward",
            "_cudnn_attention_forward",
            "_efficient_attention_backward",
            "_efficient_attention_forward",
            "_flash_attention_backward",
            "_flash_attention_forward",
            "_scaled_dot_product_attention_math_for_mps",
            "_scaled_dot_product_cudnn_attention",
            "_scaled_dot_product_cudnn_attention_backward",
            "_scaled_dot_product_efficient_attention",
            "_scaled_dot_product_efficient_attention_backward",
            "_scaled_dot_product_flash_attention",
            "_scaled_dot_product_flash_attention_backward",
            "_scaled_dot_product_fused_attention_overrideable",
            "_scaled_dot_product_fused_attention_overrideable_backward"]);
        Register(Reshape, ["reshape_as", "view_as", "reshape", "_reshape_copy", "view", "view_copy", "ravel", "atleast_1d", "atleast_2d",
            "atleast_3d", "_reshape_alias", "_reshape_alias_copy", "_unsafe_view", "as_strided", "as_strided_copy"]);
        Register(Reshape, ["unflatten"], "int");
        Register(Squeeze, ["squeeze", "squeeze_copy"], "", "dim", "dims");
        Register(Reshape, ["resize", "resize_as", "_resize_output"], "", "out");
        Register(Reshape, ["as_strided_", "resize_", "resize_as_", "_resize_output_"]);
        Register(Squeeze, ["squeeze_"], "", "dim", "dims");
        Register(Unsqueeze, ["unsqueeze_"]);
        Register(OperationKind.Transpose, ["t_", "transpose_", "swapaxes_", "swapdims_"]);
        Register(Unsqueeze, ["unsqueeze", "unsqueeze_copy"]);
        Register(Reshape, ["atleast_1d", "atleast_2d", "atleast_3d"], "Sequence");
        Register(MeshGrid, ["meshgrid"], "", "indexing");
        Register(FlattenDense, ["flatten_dense_tensors"]);
        Register(Slice, ["unflatten_dense_tensors"]);
        Register(Gather, ["combinations"]);
        Register(Reshape, ["_ncf_unsqueeze", "_ncf_view"]);
        Register(Reshape, ["_reshape_from_tensor"]);
        Register(ConstantOfShape, ["_new_zeros_with_same_feature_meta"], "", "out");
        Register(CartesianProduct, ["cartesian_prod"]);
        Register(ChunkConcat, ["_chunk_cat"]);
        Register(BlockDiagonal, ["block_diag"]);
        Register(Expand, ["broadcast_tensors"]);
        Register(Expand, ["expand_as", "expand", "expand_copy", "broadcast_to"]);
        Register(Tile, ["repeat", "tile"]);
        Register(RepeatInterleave, ["repeat_interleave"], "self_int", "self_Tensor", "Tensor", "Tensor_out");
        Register(OperationKind.Frexp, ["frexp"], "Tensor");
        Register(Gather, ["embedding", "index_select"]);
        Register(GatherND, ["index", "_unsafe_index"], "Tensor", "Tensor_hacked_twin");
        Register(GatherND, ["_unsafe_masked_index"]);
        Register(ScatterND, ["_unsafe_masked_index_put_accumulate"]);
        Register(ScatterND, ["index_put", "_unsafe_index_put"], "", "hacked_twin");
        Register(ScatterND, ["_index_put_impl"]);
        InPlace(["index_put", "_index_put_impl"], "", "hacked_twin");
        WithOutput("Tensor_out", ["index"]);
        WithOutput("out", ["index_put", "_index_put_impl"]);
        Register(GatherElements, ["gather", "take_along_dim"]);
        Register(GatherGradient, ["embedding_backward", "embedding_dense_backward", "index_select_backward"]);
        Register(GatherElementsGradient, ["gather_backward"]);
        Register(OperationKind.EmbeddingBagGradient, ["_embedding_bag_backward", "_embedding_bag_dense_backward",
            "_embedding_bag_per_sample_weights_backward"]);
        Register(OperationKind.EmbeddingBag, ["embedding_bag", "_embedding_bag", "_embedding_bag_forward_only"]);
        Register(OperationKind.EmbeddingBag, ["embedding_bag"], "padding_idx");
        Register(Quantile, ["median", "nanmedian"]);
        Register(OrderStatistics, ["median", "nanmedian"], "dim");
        Register(OrderStatistics, ["kthvalue", "mode"]);
        Register(Quantile, ["quantile", "nanquantile"], "", "scalar");
        Register(MaxUnpool, ["max_unpool2d", "max_unpool3d"]);
        Register(SearchSorted, ["searchsorted", "bucketize"], "Tensor", "Scalar");
        Register(IsIn, ["isin"], "Tensor_Tensor", "Tensor_Scalar", "Scalar_Tensor");
        Register(RNN, ["rnn_relu_cell", "rnn_tanh_cell"]);
        Register(GRU, ["gru_cell"]);
        Register(LSTM, ["lstm_cell"]);
        Register(RNN, ["rnn_relu", "rnn_tanh"], "input", "data");
        Register(GRU, ["gru"], "input", "data");
        Register(RecurrentGradient, ["mkldnn_rnn_layer_backward", "lstm_mps_backward",
            "_cudnn_rnn_backward", "miopen_rnn_backward"], "", "out");
        Register(LSTM, ["quantized_lstm"], "input", "data", "input_legacy", "data_legacy");
        Register(GRU, ["quantized_gru"], "input", "data", "input_legacy", "data_legacy");
        Register(LSTM, [LayerPack,LayerState], "", "out");
        Register(LSTM, ["mkldnn_rnn_layer", "_lstm_mps", "_cudnn_rnn", "miopen_rnn"], "", "out");
        Register(LSTM, ["lstm"], "input", "data");
        Register(ScatterElements, ["scatter_add", "index_copy", "index_add", "index_reduce"]);
        Register(ScatterElements, ["index_fill"], "int_Scalar", "int_Tensor");
        Register(ScatterElements, ["scatter"], "src", "value", "reduce", "value_reduce");
        Register(ScatterElements, ["scatter_reduce"], "two");
        Register(Slice, ["slice", "slice_copy"], "Tensor");
        Register(Identity, ["_add_batch_dim"]);
        Register(OperationKind.Transpose, ["_remove_batch_dim"]);
        Register(Identity, ["slice_inverse"]);
        Register(Slice, ["select", "select_copy"], "int");
        Register(Slice, ["chunk", "unsafe_chunk"]);
        Register(Slice, ["split"], "", "Tensor", "sizes");
        Register(Slice, ["split_with_sizes"]);
        Register(Slice, ["split_copy", "unsafe_split"], "Tensor", "Tensor_out");
        Register(Slice, ["split_with_sizes_copy", "unsafe_split_with_sizes"], "", "out");
        Register(Slice, ["tensor_split"], "indices", "sections", "tensor_indices_or_sections");
        Register(Slice, ["dsplit", "hsplit", "vsplit"], "array", "int");
        Register(Slice, ["unbind"], "int");
        Register(Slice, ["unbind_copy"], "int", "int_out");
        Register(SliceScatter, ["slice_scatter", "select_scatter", "as_strided_scatter"]);
        Register(SliceGradient, ["slice_backward", "select_backward"]);
        Register(Slice, ["narrow", "narrow_copy", "flip", "fliplr", "flipud"]);
        Register(Slice, ["narrow"], "Tensor");
        Register(DepthToSpace, ["pixel_shuffle"]);
        Register(SpaceToDepth, ["pixel_unshuffle"]);
        Register(ChannelShuffle, ["channel_shuffle", "native_channel_shuffle"]);
        Register(Resize, ["__interpolate", "__upsample_bilinear"], "", "size_list", "scale_list", "size_list_scale_list");
        Register(Resize, ["__upsample", "__upsample_nearest"], "", "size_list");
        Register(Resize, ["upsample_nearest1d", "upsample_nearest2d", "upsample_nearest3d",
            "_upsample_nearest_exact1d", "_upsample_nearest_exact2d", "_upsample_nearest_exact3d"], "", "vec");
        Register(Resize, ["upsample_linear1d", "upsample_bilinear2d", "upsample_trilinear3d"], "", "vec");
        Register(Resize, ["upsample_bicubic2d", "_upsample_bilinear2d_aa", "_upsample_bicubic2d_aa"], "", "vec");
        Register(null, DedicatedOutputs.ResizeDerivatives);
        Register(OperationKind.PaddingGradient, ["reflection_pad1d_backward", "reflection_pad2d_backward", "reflection_pad3d_backward",
            "replication_pad1d_backward", "replication_pad2d_backward", "replication_pad3d_backward"]);
        Register(Pad, ["pad", "_pad_enum", "_pad_circular", "constant_pad_nd", "reflection_pad1d",
            "reflection_pad2d", "reflection_pad3d", "replication_pad1d", "replication_pad2d", "replication_pad3d"]);
        Register(OperationKind.Clip, ["clamp", "clip", "hardtanh", "relu6", "_saturate_weight_to_fp16"]);
        Register(TensorClamp, ["clamp", "clip"], "Tensor");
        Register(AddRelu, ["_add_relu"], "Tensor", "Scalar");
        Register(Threshold, ["threshold"]);
        Register(null, ["_softmax_backward_data", "_log_softmax_backward_data"]);
        Register(null, ["nll_loss", "nll_loss2d", "nll_loss_nd", "cross_entropy_loss",
            "nll_loss_forward", "nll_loss2d_forward", "nll_loss_backward", "nll_loss2d_backward"]);
        Register(null, ["im2col", "col2im"]);
        Register(null, ["affine_grid_generator", "grid_sampler", "grid_sampler_2d", "grid_sampler_3d"]);
        Register(null, ["_grid_sampler_2d_cpu_fallback", "grid_sampler_2d_backward", "grid_sampler_3d_backward",
            "_grid_sampler_2d_cpu_fallback_backward", "affine_grid_generator_backward"]);
        Register(null, ["unfold", "unfold_copy", "unfold_backward"]);
        Register(null, ["diag", "diagonal", "diagonal_copy", "diagonal_backward", "linalg_diagonal",
            "diag_embed", "diagonal_scatter", "trace", "trace_backward"]);
        Register(OperationKind.InactiveDropout, ["dropout", "alpha_dropout", "feature_dropout", "feature_alpha_dropout"]);
        Register(OperationKind.InactiveDropout, ["native_dropout"]);
        Register(LogSigmoid, ["log_sigmoid_forward"]);
        Register(PReluGradient, ["_prelu_kernel_backward"]);
        Register(GeluGradient, ["infinitely_differentiable_gelu_backward"]);
        Register(OperationKind.GradientScale, ["_amp_update_scale", "_amp_foreach_non_finite_check_and_unscale"], "", "out");
        Register(OperationKind.GradientScale, ["_amp_update_scale_", "_amp_foreach_non_finite_check_and_unscale_"]);
        Register(OptimizerStep, ["_fused_sgd", "_fused_adam", "_fused_adamw", "_fused_adagrad"],
            "", "tensor_lr", "out", "tensor_lr_out");
        Register(OptimizerStep, ["_fused_sgd_", "_fused_adam_", "_fused_adamw_", "_fused_adagrad_"], "", "tensor_lr");
        Register(CtcLoss, ["_cudnn_ctc_loss"], "", "Tensor");
        Register(CtcLoss, ["_ctc_loss"], "", "Tensor");
        Register(CtcLoss, ["ctc_loss"], "IntList", "Tensor");
        Register(CtcGradient, ["_ctc_loss_backward"], "", "Tensor", "out");
        Register(BinaryProbabilityLoss, ["binary_cross_entropy"], "", "out");
        Register(BinaryProbabilityGradient, ["binary_cross_entropy_backward"], "", "grad_input");
        Register(TopK, ["msort"], "", "out");
        Register(OperationKind.Histogram, ["histogramdd"], "", "int_bins", "TensorList_bins");
        Register(OperationKind.Histogram, ["_histogramdd_bin_edges"], "", "out");
        Register(OperationKind.Histogram, ["histc", "_histogramdd_from_bin_cts", "_histogramdd_from_bin_tensors"], "", "out");
        Register(OperationKind.Histogram, ["histogram"], "bin_ct", "bins_tensor");
        Register(OperationKind.BinCount, ["bincount"], "", "out");
        Register(OperationKind.Covariance, ["cov"]);
        Register(OperationKind.Correlation, ["corrcoef"]);
        Register(OperationKind.NonZero, ["argwhere", "nonzero", "nonzero_numpy", "where"]);
        Register(OperationKind.Compress, ["masked_select"]);
        Register(OperationKind.NonZero, ["nonzero"], "out");
        Register(OperationKind.Compress, ["masked_select"], "out");
        Register(OperationKind.Unique, ["_unique", "_unique2", "unique_dim", "unique_consecutive", "unique_dim_consecutive"]);
        Register(OperationKind.MarginObjective, ["multi_margin_loss", "multilabel_margin_loss"], "", "out");
        Register(OperationKind.MarginObjective, ["multilabel_margin_loss_forward"]);
        Register(OperationKind.MarginGradient, ["multi_margin_loss_backward", "multilabel_margin_loss_backward"], "", "grad_input");
        Register(null, ["glu", "glu_backward", "glu_jvp"]);
        Register(null, ["glu_backward_jvp", "rrelu_with_noise_backward"], "", "out");
        Register(ReplaceNonFinite, ["nan_to_num"]);
        Register(null, ["binary_cross_entropy_with_logits", "soft_margin_loss", "soft_margin_loss_backward",
            "hinge_embedding_loss", "margin_ranking_loss", "kl_div", "poisson_nll_loss",
            "cosine_embedding_loss", "triplet_margin_loss"]);
        WithOutput("out", ["soft_margin_loss", "binary_cross_entropy_with_logits"]);
        WithOutput("grad_input", ["soft_margin_loss_backward"]);
        Register(null, ["l1_loss", "mse_loss", "smooth_l1_loss", "huber_loss",
            "mse_loss_backward", "smooth_l1_loss_backward", "huber_loss_backward"]);
        Register(Max, ["clamp_min"], "", "Tensor");
        Register(Min, ["clamp_max"], "", "Tensor");
        Register(Elu, ["elu"]);
        Register(Celu, ["celu"]);
        Register(Selu, ["selu"]);
        Register(HardSigmoid, ["hardsigmoid"]);
        Register(HardSwish, ["hardswish"]);
        Register(LeakyRelu, ["rrelu_with_noise"], "", "out");
        Register(LeakyRelu, ["rrelu_with_noise_", "rrelu_with_noise_functional"]);
        Register(LeakyRelu, ["leaky_relu", "rrelu"]);
        Register(Mish, ["mish"]);
        Register(Shrink, ["hardshrink", "softshrink"]);
        Register(IsInf, ["isinf", "isposinf", "isneginf"]);
        Register(IsFinite, ["isfinite"]);
        Register(NotEqual, ["ne", "not_equal"], "Scalar", "Tensor");
        Register(Trunc, ["fix"]);
        Register(null, ["logaddexp", "logaddexp2", "hypot", "heaviside", "fmin", "fmax"]);
        Register(Mod, ["fmod"], "Scalar", "Tensor");
        Register(Remainder, ["remainder"], "Scalar", "Tensor", "Scalar_Tensor");
        Register(FloorDivide, ["floor_divide"], "", "Scalar");
        Register(PRelu, ["prelu", "_prelu_kernel"]);
        Register(GlobalAveragePool, ["adaptive_avg_pool1d", "adaptive_avg_pool2d", "adaptive_avg_pool3d",
            "_adaptive_avg_pool2d", "_adaptive_avg_pool3d"]);
        Register(AveragePool, ["avg_pool1d", "avg_pool2d", "avg_pool3d"]);
        Register(null, ["avg_pool2d_backward", "avg_pool3d_backward", "_adaptive_avg_pool2d_backward",
            "_adaptive_avg_pool3d_backward"]);
        Register(MaxPool, ["max_pool1d", "max_pool2d", "max_pool3d"]);
        Register(DiagonalScatter, ["fill_diagonal_"]);
        Register(CumulativeExtrema, ["_cummax_helper", "_cummin_helper"]);
        Register(CumulativeExtrema, ["cummax", "cummin"]);
        Register(GatherElementsGradient, ["cummaxmin_backward"]);
        Register(FractionalPool, ["fractional_max_pool2d", "fractional_max_pool3d"]);
        Register(IndexedMaxPoolGradient, ["fractional_max_pool2d_backward", "fractional_max_pool3d_backward"], "", "grad_input");
        Register(IndexedMaxPoolGradient, ["max_pool2d_backward"]);
        Register(IndexedMaxPoolGradient, ["adaptive_max_pool2d_backward", "adaptive_max_pool3d_backward",
            "max_pool2d_with_indices_backward", "max_pool3d_with_indices_backward"]);
        Register(IndexedMaxPool, ["adaptive_max_pool1d", "adaptive_max_pool2d", "adaptive_max_pool3d",
            "max_pool1d_with_indices", "max_pool2d_with_indices", "max_pool3d_with_indices"]);
        Register(Round, ["round"], "decimals");
        Register(Round, ["special_round"]);
        Register(Identity, ["alias_copy", "clone", "alias", "positive", "contiguous", "real", "conj",
            "resolve_neg", "resolve_conj", "conj_physical", "_conj_physical"]);
        Register(Identity, ["detach_copy", "lift_fresh_copy"]);
        Register(Identity, ["_foobar", "_test_functorch_fallback", "_test_warn_in_autograd"], "", "out");
        Register(Identity, ["_test_check_tensor", "_test_parallel_materialize", "_test_string_default"]);
        Register(Identity, ["_test_autograd_multiple_dispatch"], "fullcoverage", "fullcoverage_out", "ntonly");
        Register(Reshape, ["_test_autograd_multiple_dispatch_view"]);
        Register(Reshape, ["_test_autograd_multiple_dispatch_view_copy"], "", "out");
        Register(OperationKind.Constant, ["_test_ambiguous_defaults"], "a", "b");
        Register(Add, ["_test_optional_intlist", "_test_optional_floatlist", "_test_optional_filled_intlist"], "", "out");
        Register(Sub, ["_test_serialization_subcmul"]);
        Register(Identity, ["cpu", "data", "detach", "detach_", "lift_fresh", "_lazy_clone",
            "_autocast_to_full_precision", "_to_cpu"]);
        Register(Identity, ["lift"], "", "out");
        Register(Cast, ["as_tensor"]);
        Register(Cast, ["to"], "device", "prim_Device", "prim_dtype", "prim_other");
        Register(Cast, ["_to_copy", "_cast_Long", "_cast_Float"]);
        Register(Cast, ["to"], "dtype", "dtype_layout");
        Register(CastLike, ["to"], "other");
        Register(CastLike, ["type_as"]);
        Register(null, ["add", "sub", "subtract", "mul", "multiply", "div", "divide", "true_divide", "eq",
            "gt", "greater", "ge", "greater_equal", "lt", "less", "le", "less_equal"], "Scalar", "Tensor");
        Register(Div, ["div", "divide"], "Tensor_mode", "Scalar_mode");
        Register(Sub, ["rsub"], "Scalar", "Tensor");
        Register(Mul, ["square"]);
        Register(Pow, ["pow"], "Scalar", "Tensor_Scalar", "Tensor_Tensor");
        Register(Not, ["bitwise_not"]);
        Register(And, ["bitwise_and"], "Scalar", "Scalar_Tensor", "Tensor");
        Register(And, ["__and__"], "Scalar", "Tensor");
        Register(Or, ["bitwise_or"], "Scalar", "Scalar_Tensor", "Tensor");
        Register(Or, ["__or__"], "Scalar", "Tensor");
        Register(Xor, ["bitwise_xor"], "Scalar", "Scalar_Tensor", "Tensor");
        Register(Xor, ["__xor__"], "Scalar", "Tensor");
        Register(BitShift, ["__lshift__", "__rshift__", "__ilshift__", "__irshift__"], "Scalar", "Tensor");
        Register(BitShift, ["bitwise_left_shift", "bitwise_right_shift"], "Tensor", "Tensor_Scalar", "Scalar_Tensor");
        Register(And, ["__iand__"], "Scalar", "Tensor");
        Register(Or, ["__ior__"], "Scalar", "Tensor");
        Register(Xor, ["__ixor__"], "Scalar", "Tensor");
        InPlace(["bitwise_left_shift", "bitwise_right_shift"], "Tensor", "Tensor_Scalar");
        WithOutput("Tensor_out", ["__lshift__", "__rshift__", "bitwise_left_shift", "bitwise_right_shift"]);
        WithOutput("Scalar_out", ["__lshift__", "__rshift__"]);
        WithOutput("Tensor_Scalar_out", ["bitwise_left_shift", "bitwise_right_shift"]);
        WithOutput("Scalar_Tensor_out", ["bitwise_left_shift", "bitwise_right_shift"]);
        Register(Max, ["max"], "other");
        Register(Min, ["min"], "other");
        Register(Where, ["where"], "self", "Scalar", "ScalarSelf", "ScalarOther");
        Register(Where, ["masked_fill"], "Scalar", "Tensor");
        Register(Compress, ["set"], "", "out");
        Register(Compress, ["set_"]);
        Register(ExpandLike, ["set", "set_"], "source_Storage", "source_Storage_storage_offset");
        Register(ExpandLike, ["set"], "source_Storage_out", "source_Storage_storage_offset_out");
        Register(ExpandLike, ["set_data"]);
        Register(ExpandLike, ["_copy_from"], "", "out");
        Register(Identity, ["_copy_from_and_resize"], "", "out");
        Register(ExpandLike, ["copy", "zero", "zeros_like", "ones_like", "full_like"]);
        Register(ExpandLike, ["fill"], "Scalar", "Tensor");
        Register(ExpandLike, ["copy_"], "Tensor", "int", "float");
        Register(ExpandLike, ["set"], "source_Tensor", "source_Tensor_out");
        Register(ExpandLike, ["set_"], "source_Tensor", "source_Tensor_storage_offset");
        Register(MatMul, ["matmul", "linalg_matmul", "mm", "bmm", "_grouped_mm", "dot", "vdot", "inner", "mv",
            "linalg_vecdot"]);
        Register(ReduceSum, ["sum"], "", "dim_IntList");
        Register(CumSum, ["cumsum"]);
        Register(CumProd, ["cumprod"]);
        Register(Trilu, ["triu", "tril"]);
        Register(Det, ["det", "linalg_det"]);
        Register(OperationKind.MatrixPower, ["matrix_power", "linalg_matrix_power"]);
        Register(null, ["fake_quantize_per_tensor_affine", "fake_quantize_per_tensor_affine_cachemask_backward",
            "fake_quantize_per_channel_affine_cachemask_backward"]);
        Register(Einsum, ["einsum", "tensordot"]);
        Register(Einsum, ["einsum"], "sublist");
        Register(CrossProduct, ["cross", "linalg_cross"]);
        Register(KroneckerProduct, ["kron"]);
        Register(BilinearProduct, ["bilinear"]);
        Register(MultiDot, ["chain_matmul", "linalg_multi_dot"]);
        Register(ReduceMean, ["mean"], "", "dim");
        Register(ReduceProd, ["prod"], "", "dim_int");
        Register(ReduceMax, ["amax", "max"]);
        Register(ReduceMin, ["amin", "min"]);
        Register(Extrema, ["min", "max"], "dim");
        Register(Extrema, ["aminmax"]);
        Register(Extrema, ["_aminmax"], "", "dim");
        Register(ArgMax, ["argmax"]);
        Register(ArgMin, ["argmin"]);
        Register(ReduceAll, ["all"], "", "dim", "dims");
        Register(ReduceAny, ["any"], "", "dim", "dims");
        Register(ReduceAll, ["_is_all_true"]);
        Register(ReduceAny, ["_is_any_true"]);
        Register(NaNSum, ["nansum"]);
        Register(NaNMean, ["nanmean"]);
        Register(StandardDeviation, ["std", "std_mean"], "", "dim", "correction");
        Register(Variance, ["var", "var_mean"], "", "dim", "correction");
        Register(TopK, ["topk"]);
        Register(TopK, ["sort", "argsort"], "", "stable");
        Register(ReduceLogSumExp, ["logsumexp", "special_logsumexp"]);
        Register(ReduceL2, ["norm"], "Scalar", "ScalarOpt_dim", "ScalarOpt_dim_dtype", "ScalarOpt_dtype");
        Register(ReduceL2, ["linalg_vector_norm", "linalg_norm"]);
        Register(ReduceL2, ["norm_except_dim"]);
        Register(null, ["dist", "pairwise_distance", "cosine_similarity", "cdist", "pdist",
            "_cdist_forward", "_cdist_backward", "_pdist_forward", "_pdist_backward", "_euclidean_dist"]);
        Register(WeightNormalization, ["_weight_norm", "_weight_norm_interface"]);
        Register(WeightNormalizationGradient, ["_weight_norm_interface_backward", "_weight_norm_differentiable_backward"]);
        // native_norm dispatches only to sparse layouts, unlike norm and linalg_vector_norm.
        Register(ReduceL2, ["frobenius_norm"], "dim");
        Register(ReduceL2, ["linalg_matrix_norm"], "str_ord");
        Register(ReduceL2, ["linalg_norm"], "ord_str");
        Register(OperationKind.ColumnNorm, ["linalg_matrix_norm"]);
        Register(OperationKind.SliceRenorm, ["renorm"]);
        Register(Vandermonde, ["vander", "linalg_vander"]);
        Register(SafeSoftmax, ["_safe_softmax"]);
        Register(MaskedSoftmax, ["_masked_softmax"]);
        Register(MaskedSoftmaxGradient, ["_masked_softmax_backward"]);
        Register(Softmax, ["_softmax", "special_softmax"]);
        Register(Softmax, ["softmax"], "int");
        Register(LogSoftmax, ["_log_softmax", "special_log_softmax"]);
        Register(LogSoftmax, ["log_softmax"], "int");
        Register(OperationKind.Stack, ["stack", "_stack"]);
        Register(OperationKind.Roll, ["roll"]);
        Register(OperationKind.Rot90, ["rot90"]);
        Register(Concat, ["cat", "concat", "concatenate", "hstack", "vstack", "dstack", "row_stack",
            "column_stack"]);
        Register(Flatten, ["flatten"], "using_ints");
        Register(OperationKind.Transpose, ["permute", "permute_copy", "swapdims", "swapaxes", "t", "t_copy",
            "adjoint"]);
        Register(OperationKind.Transpose, ["transpose", "transpose_copy"], "int");
        Register(OperationKind.Transpose, ["moveaxis", "movedim"], "int", "intlist");
        Register(OperationKind.Transpose, ["mH", "mT", "matrix_H"], "", "a");
        Register(OperationKind.Transpose, ["numpy_T"], "", "a");
        Register(DiagonalEmbedding, ["diagflat"]);
        Register(OperationKind.BitCast, ["view", "view_copy"], "dtype");
        Register(OperationKind.Conv, ["conv_tbc"], "", "out");
        Register(OperationKind.ProductGradient, ["linear_backward", "matmul_backward"]);
        Register(OperationKind.ConvolutionGradient, ["conv_tbc_backward", "convolution_backward"]);
        Register(OperationKind.ConvolutionGradient, ["_slow_conv2d_backward"], "output_mask");
        Register(OperationKind.Cast, ["_cast_Double"]);
        Register(OperationKind.Pow, ["float_power"], "Scalar", "Tensor_Scalar", "Tensor_Tensor",
            "Scalar_out", "Tensor_Scalar_out", "Tensor_Tensor_out");
        Register(OperationKind.Pow, ["float_power_"], "Scalar", "Tensor");
        Register(OperationKind.RandomSample, ["rand", "randn"], "", "generator", "names", "generator_with_names",
            "out", "generator_out", "names_out", "generator_with_names_out");
        Register(OperationKind.RandomSample, ["rand_like", "randn_like"], "", "generator", "out", "generator_out");
        Register(OperationKind.RandomSample, ["randint"], "", "generator", "low", "low_generator",
            "out", "generator_out", "low_out", "low_generator_out");
        Register(OperationKind.RandomSample, ["randint_like"], "", "generator", "low_dtype", "low_generator_dtype",
            "out", "generator_out", "low_dtype_out", "low_generator_dtype_out");
        Register(OperationKind.RandomSample, ["normal"], "Tensor_Tensor", "Tensor_float", "float_Tensor", "float_float",
            "Tensor_Tensor_out", "Tensor_float_out", "float_Tensor_out", "float_float_out", "out");
        Register(OperationKind.RandomSample, ["normal_", "normal_functional", "uniform_"]);
        Register(OperationKind.RandomSample, ["_no_grad_normal_", "_no_grad_uniform_"]);
        Register(ExpandLike, ["_no_grad_zero_", "_no_grad_fill_"]);
        Register(OperationKind.RandomSample, ["uniform"], "", "out");
        Register(OperationKind.RandomSample, ["random", "random_"], "", "from", "to");
        Register(OperationKind.RandomSample, ["random"], "out", "from_out", "to_out");
        Register(OperationKind.RandomSample, ["bernoulli"], "", "out", "p", "float_out", "Tensor", "Tensor_out");
        Register(OperationKind.RandomSample, ["bernoulli_"], "float", "Tensor");
        Register(OperationKind.RandomSample,
            ["_standard_gamma", "_sample_dirichlet", "poisson", "binomial", "multinomial"], "", "out");
        Register(OperationKind.CounterRandom, ["_fill_mem_eff_dropout_mask_"]);
        Register(OperationKind.SobolSequence, ["_sobol_engine_initialize_state_", "_sobol_engine_scramble_",
            "_sobol_engine_ff_", "_sobol_engine_draw"]);
        Register(OperationKind.RandomSample, ["randperm"], "", "generator", "out", "generator_out");
        Register(OperationKind.RandomSample, ["log_normal"], "", "out");
        Register(OperationKind.RandomSample, ["log_normal_"]);
        Register(OperationKind.RandomSample, ["cauchy", "exponential", "geometric"], "", "out");
        Register(OperationKind.RandomSample, ["cauchy_", "exponential_", "geometric_"]);
        Register(OperationKind.RandomSample, ["randint_like"], "Tensor", "Tensor_out", "Tensor_generator", "Tensor_generator_out");
        Register(Conv, ["conv1d", "conv2d", "conv3d"], "", "padding");
        Register(ConvTranspose, ["conv_transpose1d", "slow_conv_transpose2d", "slow_conv_transpose3d"]);
        Register(ConvTranspose, ["conv_transpose2d", "conv_transpose3d"], "input");
        Register(Conv, ["convolution", "_convolution", "_convolution_mode", "_slow_conv2d_forward",
            "slow_conv3d", "slow_conv3d_forward", "slow_conv_dilated2d", "slow_conv_dilated3d",
            "thnn_conv2d", "_conv_depthwise2d", "conv_depthwise3d"]);

        // A trailing underscore is never sufficient. Only reviewed shape-preserving operations
        // with a matching functional schema and an exclusive FX temporary can be lowered.
        InPlace(["abs", "absolute", "acos", "acosh", "arccos", "arccosh", "arcsin", "arcsinh", "arctan",
            "arctanh", "asin", "asinh", "atan", "atanh", "bitwise_not", "ceil", "celu", "clamp", "clamp_max",
            "clamp_min", "clip", "cos", "cosh", "elu", "erf", "exp2", "exp", "floor", "gelu", "hardsigmoid",
            "hardswish", "hardtanh", "leaky_relu", "log", "logical_and", "logical_not", "logical_or",
            "logical_xor", "mish", "neg", "negative", "reciprocal", "relu6", "relu", "round", "selu",
            "sgn", "sigmoid", "sign", "silu", "sin", "sinh", "sqrt", "square", "tan", "tanh"]);
        WithOutput("out", ["special_modified_bessel_k0", "special_modified_bessel_k1",
            "special_scaled_modified_bessel_k0", "special_scaled_modified_bessel_k1"]);
        InPlace(["i0"]);
        WithOutput("out", ["i0", "special_i0", "special_i1", "special_i0e", "special_i1e",
            "special_modified_bessel_i0", "special_modified_bessel_i1"]);
        InPlace(["erfinv"]);
        WithOutput("out", ["erfinv", "special_erfinv", "special_ndtri", "special_entr"]);
        InPlace(["erfc"]);
        WithOutput("out", ["erfc", "special_erfc", "special_erfcx", "special_ndtr", "special_log_ndtr"]);
        InPlace(["round"], "decimals");
        InPlace(["rsqrt", "log2", "log10", "trunc", "frac"]);
        InPlace(["addcmul", "addcdiv"]);
        InPlace(["lerp"], "Scalar", "Tensor");
        InPlace(["dropout", "alpha_dropout", "feature_dropout", "feature_alpha_dropout"]);
        InPlace(["masked_fill"], "Scalar", "Tensor");
        InPlace(["scatter_add", "index_copy", "index_add", "index_reduce"]);
        InPlace(["index_fill"], "int_Scalar", "int_Tensor");
        InPlace(["scatter"], "src", "value", "reduce", "value_reduce");
        InPlace(["scatter_reduce"], "two");
        InPlace(["copy", "zero"]);
        InPlace(["cumsum", "cumprod", "triu", "tril", "conj_physical", "rrelu"]);
        InPlace(["fill"], "Scalar", "Tensor");
        InPlace(["deg2rad", "rad2deg", "sinc", "logit", "log1p", "expm1"]);
        InPlace(["xlogy"], "Tensor", "Scalar_Other");
        InPlace(["add", "bitwise_and", "bitwise_or", "bitwise_xor", "div", "divide", "fmod", "mul",
            "multiply", "pow", "sub", "subtract", "true_divide"], "Scalar", "Tensor");
        InPlace(["div", "divide"], "Scalar_mode", "Tensor_mode");
        InPlace(["remainder", "floor_divide"], "Scalar", "Tensor");
        InPlace(["clamp_max", "clamp_min"], "Tensor");
        InPlace(["clamp", "clip"], "Tensor");
        InPlace(["threshold", "nan_to_num"]);
        InPlace(["_add_relu"], "Scalar", "Tensor");
        WithOutput("Tensor_out", ["clamp", "clip"]);
        WithOutput("out", ["threshold", "nan_to_num", "_add_relu"]);
        WithOutput("Scalar_out", ["_add_relu"]);
        WithOutput("out", ["mse_loss", "smooth_l1_loss", "huber_loss", "huber_loss_backward"]);
        WithOutput("grad_input", ["mse_loss_backward", "smooth_l1_loss_backward"]);
        WithOutput("grad_input", ["elu_backward", "gelu_backward", "hardshrink_backward", "hardsigmoid_backward",
            "hardtanh_backward", "leaky_relu_backward", "sigmoid_backward", "silu_backward", "softplus_backward",
            "softshrink_backward", "tanh_backward", "threshold_backward"]);
        WithOutput("out", ["_softmax_backward_data", "_log_softmax_backward_data"]);
        WithOutput("out", ["hardswish_backward"]);
        InPlace(["fix"]);
        WithOutput("out", ["fix"]);
        InPlace(["addmm"]);
        InPlace(["addr", "addmv", "baddbmm", "addbmm"]);
        InPlace(["hypot", "heaviside"]);
        WithOutput("out", ["logaddexp", "logaddexp2", "hypot", "heaviside", "fmin", "fmax"]);
        WithOutput("out", ["bmm", "linalg_matmul", "mm", "matmul", "addmm", "linear"]);
        WithOutput("out", ["addr", "addmv", "baddbmm", "addbmm"]);

        // A private floating destination stores zero or one, while the pure
        // comparison returns a boolean. Preserve this distinction in the IR.
        foreach (string name in new[] { "eq", "ge", "gt", "le", "lt", "greater",
            "greater_equal", "less", "less_equal", "ne", "not_equal" })
        {
            Register(OperationKind.NumericMask, [name + "_"], "Scalar", "Tensor");
            Register(OperationKind.NumericMask, [name], "Scalar_out", "Tensor_out");
        }

        // Explicit destinations have independent overload names. No resizing or conversion of the
        // destination is allowed. Matrix products and indexing may require non-overlapping storage.
        WithOutput("out", ["_log_softmax", "_softmax", "abs", "absolute", "acos", "acosh", "add",
            "arccos", "arccosh", "arcsin", "arcsinh", "arctan", "arctanh", "asin", "asinh", "atan", "atanh",
            "bitwise_not", "ceil", "celu", "clamp", "clamp_max", "clamp_min", "clip", "cos", "cosh", "div",
            "divide", "elu", "erf", "exp", "exp2", "floor", "gelu", "hardshrink", "hardsigmoid", "hardswish",
            "hardtanh", "leaky_relu", "log", "logical_and", "logical_not", "logical_or", "logical_xor", "max",
            "maximum", "min", "minimum", "mish", "mul", "multiply", "neg", "negative", "reciprocal", "relu",
            "round", "sgn", "sigmoid", "sign", "silu", "sin", "sinh", "softplus", "softshrink", "special_erf",
            "special_exp2", "special_expit", "special_round", "sqrt", "square", "sub", "subtract", "tan",
            "tanh", "true_divide"]);
        WithOutput("Scalar_out", ["add", "bitwise_and", "bitwise_or", "bitwise_xor", "div", "fmod", "mul", "rsub", "sub"]);
        WithOutput("Tensor_out", ["bitwise_and", "bitwise_or", "bitwise_xor", "clamp_max", "clamp_min", "fmod", "rsub"]);
        WithOutput("Scalar_out", ["masked_fill"]);
        WithOutput("Tensor_out", ["masked_fill"]);
        WithOutput("Scalar_out", ["remainder", "floor_divide"]);
        WithOutput("Tensor_out", ["remainder"]);
        WithOutput("Scalar_Tensor_out", ["remainder"]);
        WithOutput("out", ["floor_divide"]);
        WithOutput("out", ["copy", "zero"]);
        WithOutput("out", ["scatter_add", "index_copy", "index_add", "index_reduce"]);
        WithOutput("int_Scalar_out", ["index_fill"]);
        WithOutput("int_Tensor_out", ["index_fill"]);
        WithOutput("src_out", ["scatter"]);
        WithOutput("value_out", ["scatter"]);
        WithOutput("reduce_out", ["scatter"]);
        WithOutput("value_reduce_out", ["scatter"]);
        WithOutput("two_out", ["scatter_reduce"]);
        WithOutput("out", ["cumsum", "cumprod", "triu", "tril"]);
        WithOutput("out", ["slow_conv_transpose2d", "slow_conv_transpose3d"]);
        Register(Conv, ["convolution_overrideable", "_mps_convolution", "cudnn_convolution",
            "miopen_convolution", "miopen_depthwise_convolution"], "", "out");
        Register(ConvTranspose, ["_mps_convolution_transpose", "cudnn_convolution_transpose",
            "miopen_convolution_transpose"], "", "out");
        Register(CombinedConvolution, ["cudnn_convolution_relu", "cudnn_convolution_add_relu"], "", "out");
        Register(CombinedConvolution, ["miopen_convolution_relu", "miopen_convolution_add_relu"]);
        Register(OperationKind.ConvolutionGradient, ["mps_convolution_backward", "mps_convolution_transpose_backward",
            "convolution_backward_overrideable", "_convolution_double_backward"]);
        Register(GridSample, ["cudnn_grid_sampler"], "", "out");
        Register(GridSampleGradient, ["cudnn_grid_sampler_backward"]);
        Register(OperationKind.AffineGrid, ["cudnn_affine_grid_generator"], "", "out");
        Register(AffineGridGradient, ["cudnn_affine_grid_generator_backward"], "", "out");
        Register(Conv, ["_convolution"], "deprecated");
        Register(Conv, ["_nnpack_spatial_convolution"], "", "out");
        WithOutput("out", ["_conv_depthwise2d", "conv_depthwise3d", "_grid_sampler_2d_cpu_fallback"]);
        WithOutput("out", ["convolution", "_convolution", "slow_conv3d", "slow_conv_dilated2d",
            "slow_conv_dilated3d", "thnn_conv2d"]);
        WithOutput("output", ["_slow_conv2d_forward", "slow_conv3d_forward"]);
        WithOutput("out", ["argmax", "argmin"]);
        WithOutput("out", ["all", "any", "nanmean", "nansum", "std", "var"]);
        WithOutput("all_out", ["all", "any"]);
        WithOutput("dims_out", ["all", "any"]);
        WithOutput("correction_out", ["std", "var"]);
        WithOutput("out", ["sum", "mean", "prod", "logsumexp", "special_logsumexp", "frobenius_norm",
            "linalg_norm", "linalg_vector_norm", "norm"]);
        WithOutput("int_out", ["prod"]);
        WithOutput("IntList_out", ["sum"]);
        WithOutput("dtype_out", ["mean", "norm"]);
        WithOutput("str_ord_out", ["linalg_matrix_norm"]);
        WithOutput("ord_str_out", ["linalg_norm"]);
        InPlace(["renorm"]);
        WithOutput("out", ["renorm"]);
        WithOutput("ScalarOpt_dtype_out", ["norm"]);
        WithOutput("Scalar_out", ["norm"]);
        Register(OperationKind.LogCumSumExp, ["_logcumsumexp"], "", "out");
        Register(OperationKind.LogCumSumExp, ["logcumsumexp"], "", "out");
        Register(OperationKind.CumProdGradient, ["cumprod_backward"]);
        Register(OperationKind.Trapezoid, ["trapezoid"], "dx", "x");
        Register(OperationKind.Trapezoid, ["trapz"], "dx", "x");
        Register(OperationKind.CumTrapezoid, ["cumulative_trapezoid"], "dx", "x");
        Register(OperationKind.Difference, ["diff"], "", "out");
        Register(OperationKind.SumToSize, ["sum_to_size", "_grad_sum_to_size"]);
        Register(OperationKind.CountNonZero, ["count_nonzero"], "dim_IntList", "", "dim_IntList_out", "out");
        Register(OperationKind.ReduceXor, ["hash_tensor"], "", "out");
        Register(OperationKind.NonZeroStatic, ["nonzero_static"], "", "out");
        Register(OperationKind.TakeFlat, ["take"], "", "out");
        Register(OperationKind.PutFlat, ["put"], "", "out");
        Register(OperationKind.PutFlat, ["put_"]);
        Register(OperationKind.MaskedScatter, ["masked_scatter"], "", "out");
        Register(OperationKind.MaskedScatter, ["masked_scatter_"]);
        Register(OperationKind.MaskedScatterGradient, ["masked_scatter_backward"]);
        Register(OperationKind.MaskedScatter, ["masked_select_backward"]);
        Register(OperationKind.EmbeddingRenorm, ["embedding_renorm"], "", "out");
        Register(OperationKind.EmbeddingRenorm, ["embedding_renorm_", "_no_grad_embedding_renorm_"]);
        Register(OperationKind.SegmentReduction, ["segment_reduce"], "", "out");
        Register(OperationKind.SegmentGradient, ["_segment_reduce_backward"], "", "out");
        Register(OperationKind.MaskScale, ["native_dropout_backward"], "out", "");
        Register(OperationKind.MaskScale, [FusedDropout]);
        Register(OperationKind.MaskScale, ["_masked_scale"], "", "out");
        Register(OperationKind.ValueSelectionGradient, ["value_selecting_reduction_backward"]);
        Register(OperationKind.LinearSpace, ["linspace"], "Scalar_Tensor", "Tensor_Scalar", "Tensor_Tensor", "", "Scalar_Tensor_out", "Tensor_Scalar_out", "Tensor_Tensor_out", "out");
        Register(OperationKind.LogSpace, ["logspace"], "Scalar_Tensor", "Tensor_Scalar", "Tensor_Tensor", "", "Scalar_Tensor_out", "Tensor_Scalar_out", "Tensor_Tensor_out", "out");
        Register(OperationKind.Range, ["arange"], "out", "start_out");
        Register(OperationKind.Range, ["range"], "out", "out_");
        Register(OperationKind.EyeLike, ["eye"], "m_out", "out");
        Register(OperationKind.ConstantOfShape, ["full"], "names_out", "out");
        Register(OperationKind.ConstantOfShape, ["ones"], "names_out", "out");
        Register(OperationKind.ConstantOfShape, ["scalar_tensor"], "out");
        Register(OperationKind.ConstantOfShape, ["zeros"], "names_out", "out");
        Register(OperationKind.BartlettWindow, ["bartlett_window"], "out", "periodic_out");
        Register(OperationKind.BlackmanWindow, ["blackman_window"], "out", "periodic_out");
        Register(OperationKind.HammingWindow, ["hamming_window"], "out", "periodic_alpha_beta_out", "periodic_alpha_out", "periodic_out");
        Register(OperationKind.HannWindow, ["hann_window"], "out", "periodic_out");
        Register(OperationKind.KaiserWindow, ["kaiser_window"], "beta_out", "out", "periodic_out");
        Register(OperationKind.Constant, ["tril_indices"], "", "out");
        Register(OperationKind.Constant, ["triu_indices"], "", "out");
        RegisterSpecialArithmetic(entries);
        foreach (var (overload, names) in DedicatedOutputs.Groups) WithOutput(overload, names);
        WithOutput("Scalar_out", ["fill"]);
        WithOutput("Tensor_out", ["fill"]);
        WithOutput("int_out", ["log_softmax", "softmax"]);
        WithOutput("Tensor_Scalar_out", ["pow"]);
        WithOutput("Tensor_Tensor_out", ["pow"]);
        WithOutput("decimals_out", ["round"]);
        WithOutput("out_mode", ["div", "divide"]);
        WithOutput("Scalar_mode_out", ["div"]);
        WithOutput("out", ["rsqrt", "log2", "log10", "trunc", "frac"]);
        WithOutput("out", ["addcmul", "addcdiv"]);
        WithOutput("Scalar_out", ["lerp"]);
        WithOutput("Tensor_out", ["lerp"]);
        WithOutput("out", ["deg2rad", "rad2deg", "log_sigmoid", "sinc", "special_sinc", "logit",
            "special_logit", "expm1", "special_expm1", "log1p", "special_log1p", "special_xlogy", "special_xlog1py"]);
        WithOutput("OutTensor", ["xlogy"]);
        WithOutput("OutScalar_Other", ["xlogy"]);
        WithOutput("other_scalar_out", ["special_xlogy", "special_xlog1py"]);
        WithOutput("self_scalar_out", ["special_xlogy", "special_xlog1py"]);
        WithOutput("OutScalar_Self", ["xlogy"]);
        WithOutput("Scalar_Tensor_out", ["bitwise_and", "bitwise_or", "bitwise_xor"]);
        WithOutput("Scalar_out", ["pow"]);
        Register(FakeQuantize, ["_fake_quantize_learnable_per_channel_affine",
            "_fake_quantize_learnable_per_tensor_affine"], "", "out");
        Register(FakeQuantizeGradient, ["_fake_quantize_learnable_per_channel_affine_backward",
            "_fake_quantize_learnable_per_tensor_affine_backward"]);
        Register(FakeQuantize, ["_fake_quantize_per_tensor_affine_cachemask_tensor_qparams",
            "fake_quantize_per_channel_affine", "fake_quantize_per_channel_affine_cachemask",
            "fake_quantize_per_tensor_affine_cachemask"]);
        Register(FakeQuantize, ["fake_quantize_per_tensor_affine"], "tensor_qparams");
        Register(FakeQuantize, ["_fused_moving_avg_obs_fq_helper_functional"]);
        Register(FakeQuantize, ["_fused_moving_avg_obs_fq_helper"], "", "out");
        Register(FakeQuantize, ["fused_moving_avg_obs_fake_quant"]);
        Register(LinearAlgebra, ["_weight_int8pack_mm"]);
        Register(LinearAlgebra, ["_scaled_mm", "_scaled_mm_v2"], "", "out");
        Register(LinearAlgebra, ["_scaled_grouped_mm", "_scaled_grouped_mm_v2"]);
        Register(LinearAlgebra, ["_mixed_dtypes_linear", "_weight_int4pack_mm_with_scales_and_zeros"]);
        Register(LinearAlgebra, ["_sparse_semi_structured_tile", "_sparse_semi_structured_apply",
            "_sparse_semi_structured_apply_dense"]);
        Register(LinearAlgebra, ["_convert_weight_to_int4pack", "_weight_int4pack_mm"]);
        Register(LinearAlgebra, ["_to_sparse_semi_structured", "_sparse_semi_structured_mm",
            "_sparse_semi_structured_addmm", "_sparse_semi_structured_linear", "_cslt_compress", "_cslt_sparse_mm"]);
        Register(LinearAlgebra, ["_convert_weight_to_int4pack_for_cpu", "_weight_int4pack_mm_for_cpu"]);
        Register(LinearAlgebra, ["_dyn_quant_pack_4bit_weight", "_dyn_quant_matmul_4bit"]);
        Register(Identity, ["to_mkldnn", "mkldnn_reorder_conv2d_weight", "mkldnn_reorder_conv3d_weight"], "", "out");
        Register(Identity, ["to_mkldnn_backward"]);
        Register(Reshape, ["_mkldnn_reshape"], "", "out");
        Register(OperationKind.Transpose, ["_mkldnn_transpose"], "", "out");
        Register(OperationKind.Transpose, ["_mkldnn_transpose_"]);
        Register(OperationKind.Gemm, ["mkldnn_linear"], "", "out");
        Register(Conv, ["mkldnn_convolution"], "", "out");
        Register(MaxPool, ["mkldnn_max_pool2d", "mkldnn_max_pool3d"], "", "out");
        Register(IndexedMaxPoolGradient, ["mkldnn_max_pool2d_backward", "mkldnn_max_pool3d_backward"], "", "out");
        Register(GlobalAveragePool, ["mkldnn_adaptive_avg_pool2d"], "", "out");
        Register(AveragePoolGradient, ["mkldnn_adaptive_avg_pool2d_backward"], "", "out");
        Register(MatMul, ["mkldnn_linear_backward_input"], "", "out");
        Register(OperationKind.ProductGradient, ["mkldnn_linear_backward", "mkldnn_linear_backward_weights"]);
        Register(LinearAlgebra, ["fbgemm_pack_gemm_matrix_fp16", "fbgemm_linear_fp16_weight",
            "fbgemm_linear_fp16_weight_fp32_activation"]);
        Register(LinearAlgebra, ["fbgemm_linear_fp16_weight", "fbgemm_linear_fp16_weight_fp32_activation"], "out");
        Register(LinearAlgebra, ["quantized_rnn_relu_cell", "quantized_rnn_tanh_cell",
            "quantized_gru_cell", "quantized_lstm_cell"]);
        Register(LinearAlgebra, ["_wrapped_linear_prepack", "_wrapped_quantized_linear_prepacked"]);
        Register(LinearAlgebra, ["fbgemm_pack_quantized_matrix", "fbgemm_linear_int8_weight",
            "fbgemm_linear_int8_weight_fp32_activation"]);
        Register(LinearAlgebra, ["fbgemm_pack_quantized_matrix"], "KN");
        Register(LinearAlgebra, ["_convert_indices_from_coo_to_csr", "_convert_indices_from_csr_to_coo"], "", "out");
        Register(Shape, ["_nested_compute_contiguous_strides_offsets"]);
        Register(LinearAlgebra, ["to_sparse", "_to_sparse"], "", "sparse_dim");
        Register(LinearAlgebra, ["to_sparse_csr", "_to_sparse_csr", "to_sparse_csc", "_to_sparse_csc",
            "to_sparse_bsr", "_to_sparse_bsr", "to_sparse_bsc", "_to_sparse_bsc"]);
        Register(LinearAlgebra, ["sparse_coo_tensor"], "indices", "indices_size", "size", "size_out");
        Register(LinearAlgebra, ["_sparse_coo_tensor_with_dims"], "", "out");
        Register(LinearAlgebra, ["_sparse_coo_tensor_with_dims_and_tensors"], "out");
        Register(LinearAlgebra, ["_spsolve"]);
        Register(LinearAlgebra, ["sparse_csr_tensor", "sparse_bsr_tensor"], "crow_col_value", "crow_col_value_size");
        Register(LinearAlgebra, ["sparse_csc_tensor", "sparse_bsc_tensor"], "ccol_row_value", "ccol_row_value_size");
        Register(LinearAlgebra, ["sparse_compressed_tensor"], "comp_plain_value", "comp_plain_value_size");
        Register(LinearAlgebra, ["_sparse_coo_tensor_unsafe", "_sparse_coo_tensor_with_dims_and_tensors",
            "_sparse_csr_tensor_unsafe", "_sparse_csc_tensor_unsafe", "_sparse_bsr_tensor_unsafe",
            "_sparse_bsc_tensor_unsafe", "_sparse_compressed_tensor_unsafe", "to_dense", "_to_dense"]);
        Register(LinearAlgebra, ["_sparse_sum"], "", "dtype", "dim", "dim_dtype", "dim_out");
        Register(LinearAlgebra, ["_to_dense"], "out");
        Register(LinearAlgebra, ["native_norm"], "", "out", "ScalarOpt_dim_dtype", "ScalarOpt_dim_dtype_out");
        Register(LinearAlgebra, ["_spdiags", "coalesce", "_coalesce", "_coalesced",
            "_sparse_broadcast_to", "_sparse_broadcast_to_copy"]);
        Register(LinearAlgebra, ["_sparse_softmax", "_sparse_log_softmax"], "", "int");
        Register(LinearAlgebra, ["_coalesce", "_coalesced", "_sparse_broadcast_to_copy", "_sparse_softmax",
            "_sparse_log_softmax", "_spdiags", "_to_sparse_bsc", "_to_sparse_bsr", "_to_sparse_csc", "_to_sparse_csr"], "out");
        Register(LinearAlgebra, ["_to_sparse"], "out", "sparse_dim_out");
        Register(LinearAlgebra, ["sparse_mask", "_sparse_sum_backward", "sparse_sampled_addmm", "hspmm",
            "sparse_resize", "sparse_resize_and_clear"], "", "out");
        Register(LinearAlgebra, ["to_dense_backward", "smm"]);
        Register(LinearAlgebra, ["_sparse_csr_sum", "_sparse_csr_prod"], "dim_dtype", "dim_dtype_out");
        Register(LinearAlgebra, ["_sparse_sparse_matmul", "_sparse_mask_projection", "sspaddmm", "copy_sparse_to_sparse",
            "resize_as_sparse", "_sparse_softmax_backward_data", "_sparse_log_softmax_backward_data"], "", "out");
        Register(LinearAlgebra, ["_gather_sparse_backward", "embedding_sparse_backward", "_embedding_bag_sparse_backward"]);
        Register(LinearAlgebra, ["_coalesced_", "sparse_resize_", "sparse_resize_and_clear_",
            "copy_sparse_to_sparse_", "resize_as_sparse_"]);
        Register(LinearAlgebra, ["_nested_from_padded", "_nested_from_padded_and_nested_example",
            "_nested_tensor_from_mask", "_nested_tensor_from_tensor_list", "_nested_tensor_size",
            "_nested_tensor_strides", "_nested_tensor_storage_offsets", "_nested_view_from_buffer_copy"], "", "out");
        Register(LinearAlgebra, ["_pack_padded_sequence", "_pack_padded_sequence_backward",
            "_pad_packed_sequence", "_rowwise_prune", "_pack_sequence"]);
        Register(LinearAlgebra, ["choose_qparams_optimized"]);
        Register(LinearAlgebra, ["_nested_get_jagged_dummy", "_nested_view_from_jagged",
            "_nested_from_padded_tensor", "_nested_get_lengths",
            "_nested_get_offsets", "_nested_get_values"]);
        Register(LinearAlgebra, ["to_padded_tensor"], "", "out");
        Register(LinearAlgebra, ["_nested_view_from_jagged_copy", "_nested_get_values_copy"], "", "out");
        Register(LinearAlgebra, ["_nested_view_from_buffer", "_nested_select_backward", "_nested_sum_backward",
            "_nested_tensor_softmax_with_shape", "nested_to_padded_tensor"]);
        Register(LinearAlgebra, ["_sparse_mm_reduce_impl", "_sparse_mm_reduce_impl_backward"]);
        Register(LinearAlgebra, ["_sparse_mm"], "", "reduce");
        Register(LinearAlgebra, ["_sparse_addmm"], "", "out");
        Register(LinearAlgebra, ["_indices", "indices", "_values", "values", "crow_indices",
            "ccol_indices", "row_indices", "col_indices"]);
        Register(LinearAlgebra, ["_indices_copy", "indices_copy", "_values_copy", "values_copy", "crow_indices_copy",
            "ccol_indices_copy", "row_indices_copy", "col_indices_copy"], "", "out");
        Register(PadSequence, ["_jagged_to_padded_dense_forward", "_padded_dense_to_jagged_forward"]);
        Register(QuantizeLinear, ["_make_per_tensor_quantized_tensor", "quantize_per_tensor_dynamic"]);
        Register(QuantizeLinear, [WeightQuantization]);
        Register(QuantizeLinear, ["_empty_affine_quantized", "_empty_per_channel_affine_quantized", "empty_quantized"]);
        Register(QuantizeLinear, ["_empty_affine_quantized", "_empty_per_channel_affine_quantized", "empty_quantized"], "out");
        Register(QuantizeLinear, ["_make_per_channel_quantized_tensor", "quantize_per_channel"]);
        Register(DequantizeLinear, ["q_per_channel_scales", "q_per_channel_zero_points"]);
        Register(QuantizeLinear, ["quantize_per_tensor"], "", "tensor_qparams");
        Register(DequantizeLinear, ["dequantize"], "self", "tensor");
        Register(DequantizeLinear, ["dequantize"], "any", "list", "tensors", "tensors_out");
        Register(QuantizeLinear, ["quantize_per_tensor"], "tensors", "tensors_out");
        Register(DequantizeLinear, ["int_repr"]);
        Register(MaxPool, ["quantized_max_pool1d", "quantized_max_pool2d", "quantized_max_pool3d"]);
        Register(BatchNormalization, ["quantized_batch_norm"]);
        Register(QuantizeLinear, ["_make_per_channel_quantized_tensor", "_make_per_tensor_quantized_tensor",
            "quantize_per_channel", "quantize_per_tensor_dynamic"], "out");
        Register(QuantizeLinear, ["quantize_per_tensor"], "out", "tensor_qparams_out");
        Register(DequantizeLinear, ["dequantize"], "self_out");
        Register(DequantizeLinear, ["int_repr", "q_per_channel_scales", "q_per_channel_zero_points"], "out");
        Register(MaxPool, ["quantized_max_pool1d", "quantized_max_pool2d", "quantized_max_pool3d"], "out");
        Register(BatchNormalization, ["quantized_batch_norm"], "out");
        Register(LinearAlgebra, ["_cholesky_solve_helper", "_compute_linear_combination", "_int_mm",
            "cholesky", "cholesky_inverse", "cholesky_solve", "inverse", "linalg_cholesky", "linalg_cond",
            "linalg_eigvalsh", "linalg_householder_product", "linalg_inv", "linalg_lu_solve", "linalg_matrix_exp",
            "linalg_matrix_rank", "linalg_pinv", "linalg_solve", "linalg_solve_triangular", "linalg_svdvals",
            "linalg_tensorinv", "linalg_tensorsolve", "lu_solve", "orgqr", "ormqr"], "", "out");
        Register(LinearAlgebra, ["_autocast_to_reduced_precision"]);
        Register(LinearAlgebra, ["_cast_Byte", "_cast_Char", "_cast_Short", "_cast_Half", "_cast_Int"]);
        Register(LinearAlgebra, ["_conj", "chalf", "imag", "isreal", "view_as_complex", "view_as_real"]);
        Register(LinearAlgebra, ["_conj_copy", "angle", "complex", "polar",
            "view_as_complex_copy", "view_as_real_copy"], "", "out");
        Register(LinearAlgebra, ["nuclear_norm"], "", "dim", "out", "dim_out");
        Register(LinearAlgebra, ["logdet", "slogdet"]);
        Register(LinearAlgebra, ["_linalg_det", "_linalg_eigh", "_linalg_slogdet", "_linalg_solve_ex",
            "_linalg_svd", "_lu_with_info", "geqrf", "linalg_cholesky_ex", "linalg_eigh", "linalg_inv_ex",
            "linalg_lu", "linalg_lu_factor", "linalg_lu_factor_ex", "linalg_qr", "linalg_slogdet",
            "linalg_solve_ex", "linalg_svd", "lu_unpack", "matrix_exp", "matrix_exp_backward", "pinverse", "qr",
            "svd", "triangular_solve"]);
        Register(LinearAlgebra, ["linalg_cond"], "p_str", "p_str_out");
        Register(LinearAlgebra, ["linalg_matrix_rank", "linalg_pinv"], "atol_rtol_float", "atol_rtol_float_out",
            "atol_rtol_tensor", "atol_rtol_tensor_out");
        Register(LinearAlgebra, ["linalg_matrix_rank"], "tol_tensor", "out_tol_tensor");
        Register(LinearAlgebra, ["linalg_pinv"], "rcond_tensor", "out_rcond_tensor");
        Register(Fourier, ["stft"], "", "center");
        Register(Fourier, ["istft"]);
        Register(Fourier, ["fft_fftshift", "fft_ifftshift"]);
        Register(OperationKind.Constant, ["fft_fftfreq", "fft_rfftfreq"], "", "out");
        Register(Einsum, ["_trilinear"], "", "out");
        Register(LinearAlgebra, ["_linalg_eigvals", "linalg_eig", "linalg_ldl_factor", "linalg_ldl_factor_ex", "linalg_lstsq"]);
        Register(LinearAlgebra, ["linalg_eigvals", "linalg_ldl_solve"], "", "out");
        Register(Fourier, ["_fft_c2c", "_fft_c2r", "_fft_r2c", "fft_fft", "fft_fft2", "fft_fftn",
            "fft_hfft", "fft_hfft2", "fft_hfftn", "fft_ifft", "fft_ifft2", "fft_ifftn", "fft_ihfft",
            "fft_ihfft2", "fft_ihfftn", "fft_irfft", "fft_irfft2", "fft_irfftn",
            "fft_rfft", "fft_rfft2", "fft_rfftn"], "", "out");
        Register(OperationKind.FiniteDifference, ["gradient"], "array", "scalarint", "scalararray",
            "scalarrayint", "scalarrayarray", "tensorarray", "tensorarrayint");
        RegisterMaps(entries);
        foreach (var (destination, source) in OutputTuples.Sources)
            entries.Add(destination, entries[(destination.Name, source)]);
        return entries.ToFrozenDictionary();

        void WithOutput(string overload, ReadOnlySpan<string> names)
        {
            foreach (string name in names)
                entries.Add((name, overload), entries[(OutputFunction(name, overload), OutputBase(name, overload))]);
        }

        void InPlace(ReadOnlySpan<string> names, params ReadOnlySpan<string> overloads)
        {
            foreach (string name in names)
            {
                if (overloads.IsEmpty) entries.Add((name + "_", ""), entries[(name, "")]);
                foreach (string overload in overloads)
                    entries.Add((name + "_", overload), entries[(name, PureOverload(name, overload))]);
            }
        }

        void Register(OperationKind? kind, ReadOnlySpan<string> names, params ReadOnlySpan<string> overloads)
        {
            foreach (string name in names)
            {
                var resolved = kind ?? OperationNames.Torch(name) ?? throw new InvalidOperationException(name);
                if (overloads.IsEmpty) entries.Add((name, ""), resolved);
                else foreach (string overload in overloads) entries.Add((name, overload), resolved);
            }
        }
    }

    // The same reviewed table controls registration, private-write rewriting
    // and which producers may be erased after shape and lifetime validation.
    private static class DedicatedOutputs
    {
        internal static readonly string[] ResizeDerivatives =
        [
            "upsample_nearest1d_backward", "upsample_nearest2d_backward", "upsample_nearest3d_backward",
            "_upsample_nearest_exact1d_backward", "_upsample_nearest_exact2d_backward", "_upsample_nearest_exact3d_backward",
            "upsample_linear1d_backward", "upsample_bilinear2d_backward", "upsample_trilinear3d_backward",
            "upsample_bicubic2d_backward", "_upsample_bicubic2d_aa_backward", "_upsample_bilinear2d_aa_backward"
        ];

        internal static readonly (string Overload, string[] Names)[] Groups =
        [
            ("out", ["alias_copy", "clone", "t_copy", "_reshape_alias_copy", "_unsafe_view",
                "as_strided_copy", "cat", "column_stack", "concat", "concatenate", "dstack", "expand_copy",
                "flip", "hstack", "narrow_copy", "permute_copy", "repeat", "row_stack", "squeeze_copy",
                "unsqueeze_copy", "view_copy", "vstack", "gather", "index_select", "take_along_dim"]),
            ("int_out", ["transpose_copy", "select_copy"]),
            ("dtype_out", ["view_copy"]),
            ("Tensor_out", ["slice_copy"]),
            ("dim_out", ["squeeze_copy"]),
            ("dims_out", ["squeeze_copy"]),
            ("self_out", ["where"]),
            ("stable_out", ["argsort"]),
            ("out", ["pixel_shuffle", "pixel_unshuffle", "channel_shuffle", "constant_pad_nd",
                "reflection_pad1d", "reflection_pad2d", "reflection_pad3d", "replication_pad1d",
                "replication_pad2d", "replication_pad3d", "avg_pool1d", "avg_pool2d", "avg_pool3d",
                "adaptive_avg_pool1d", "adaptive_avg_pool2d", "adaptive_avg_pool3d",
                "_adaptive_avg_pool2d", "_adaptive_avg_pool3d", "upsample_nearest1d",
                "upsample_nearest2d", "upsample_nearest3d", "_upsample_nearest_exact1d",
                "_upsample_nearest_exact2d", "_upsample_nearest_exact3d",
                "upsample_linear1d", "upsample_bilinear2d", "upsample_trilinear3d",
                "upsample_bicubic2d", "_upsample_bilinear2d_aa", "_upsample_bicubic2d_aa"]),
            ("vec_out", ["upsample_nearest2d", "upsample_bilinear2d"]),
            ("out", ["detach_copy", "lift_fresh_copy", "_to_copy", "full_like", "ones_like", "zeros_like"]),
            ("out", ["new_ones", "new_zeros", "new_full", "_neg_view_copy"]),
            ("out", ["signbit"]),
            ("out", ["stack", "_stack", "roll", "rot90", "block_diag", "_chunk_cat"]),
            ("out", ["_masked_softmax", "_masked_softmax_backward"]),
            ("out", ["nll_loss", "nll_loss2d"]),
            ("grad_input", ["adaptive_max_pool2d_backward", "adaptive_max_pool3d_backward",
                "max_pool2d_with_indices_backward", "max_pool3d_with_indices_backward"]),
            ("grad_input", ["avg_pool2d_backward", "avg_pool3d_backward", "adaptive_avg_pool3d_backward"]),
            ("out", ["max_pool2d_backward"]),
            ("out", ["_adaptive_avg_pool2d_backward", "_adaptive_avg_pool3d_backward"]),
            ("grad_input", ResizeDerivatives),
            ("grad_input", ["reflection_pad1d_backward", "reflection_pad2d_backward", "reflection_pad3d_backward",
                "replication_pad1d_backward", "replication_pad2d_backward", "replication_pad3d_backward"]),
            ("grad_input", ["nll_loss_backward", "nll_loss2d_backward"]),
            ("out", ["im2col", "col2im"]),
            ("out", ["affine_grid_generator", "grid_sampler_2d", "grid_sampler_3d"]),
            ("out", ["unfold_copy", "unfold_backward"]),
            ("out", ["slice_scatter", "select_scatter", "slice_backward", "select_backward", "as_strided_scatter"]),
            ("out", ["_addmm_activation"]),
            ("out", ["linalg_matrix_norm"]),
            ("out", ["tensordot", "cross", "linalg_cross", "kron", "chain_matmul", "linalg_multi_dot"]),
            ("out", ["dist", "_cdist_forward", "_cdist_backward", "_pdist_forward", "_pdist_backward", "_euclidean_dist"]),
            ("out", ["diag", "diagonal_copy", "diagonal_backward", "diag_embed", "diagonal_scatter", "trace"]),
            ("out", ["linalg_det", "matrix_power", "linalg_matrix_power"]),
            ("out", ["_embedding_bag_dense_backward", "_embedding_bag_per_sample_weights_backward"]),
            ("out", ["median", "nanmedian"]),
            ("out", ["quantile", "nanquantile"]),
            ("scalar_out", ["quantile", "nanquantile"]),
            ("out", ["max_unpool2d", "max_unpool3d"]),
            ("Scalar_out", ["searchsorted", "bucketize"]),
            ("Tensor_out", ["searchsorted", "bucketize"]),
            ("Tensor_Tensor_out", ["isin"]),
            ("Tensor_Scalar_out", ["isin"]),
            ("Scalar_Tensor_out", ["isin"]),
            ("out", ["glu", "glu_jvp"]),
            ("grad_input", ["glu_backward"]),
            ("out", ["outer", "ger"]),
            ("out", ["dot", "vdot", "inner", "linalg_vecdot", "mv", "embedding", "embedding_dense_backward", "amax", "amin"]),
            ("unary_out", ["max", "min"]),
            ("out", ["isinf", "isnan", "isneginf", "isposinf", "conj_physical", "_conj_physical"]),
        ];

        internal static readonly FrozenSet<(string, string)> Outputs = Groups
            .SelectMany(group => group.Names.Select(name => (name, group.Overload))).ToFrozenSet();
    }

    public static bool NeedsDedicatedOutput(LibrarySchema schema) =>
        DedicatedOutputs.Outputs.Contains((schema.Name, schema.Overload)) &&
        schema.WritesState && schema.Inputs is [.., { Out: true }] && Kind(schema) != null;

    // Erasing an indexed producer could hide an out-of-range access. Restrict
    // dead allocations to operations fully checked during shape binding.
    public static bool CanEraseAllocation(LibrarySchema schema) =>
        schema.Name is "clone" or "view_copy" or "narrow_copy" or "select_copy" or "expand_copy" or "cat"
            or "constant_pad_nd" or "isposinf" or "isneginf" or "argsort" &&
        !schema.WritesState && Kind(schema) != null && !MayAliasInput(schema);

    private static string PureOverload(string name, string overload) => name switch
    {
        "pow" or "float_power" => "Tensor_" + overload,
        "ldexp" => "Tensor",
        "floor_divide" when overload == "Tensor" => "",
        "_index_put_impl" when overload == "hacked_twin" => "",
        _ => overload
    };

    // This historical destination-only spelling has no overload without a destination.
    // FunctionalEquivalent also verifies both operand and attribute contracts.
    private static string OutputFunction(string name, string overload) =>
        (name, overload) == ("adaptive_avg_pool3d_backward", "grad_input") ? "_adaptive_avg_pool3d_backward" : name;

    private static string OutputBase(string name, string overload) => overload switch
    {
        "out" when name is "add" or "sub" or "subtract" or "mul" or "multiply" or "div" or "divide" or
            "true_divide" or "_add_relu" => "Tensor",
        "out" when name is "copysign" or "ldexp" => "Tensor",
        "out" when name is "min" or "max" => "other",
        "output" when name is "_slow_conv2d_forward" or "slow_conv3d_forward" => "",
        "grad_input" => "",
        "unary_out" when name is "min" or "max" => "",
        "out" when name is "all" or "any" or "std" or "var" => "dim",
        "all_out" when name is "all" or "any" => "",
        "out" when name is "mean" or "frobenius_norm" => "dim",
        "out" when name == "norm" => "ScalarOpt_dim",
        "dtype_out" when name == "norm" => "ScalarOpt_dim_dtype",
        "out_tol_tensor" when name == "linalg_matrix_rank" => "tol_tensor",
        "out_rcond_tensor" when name == "linalg_pinv" => "rcond_tensor",
        "dtype_out" when name == "mean" => "",
        "IntList_out" when name == "sum" => "dim_IntList",
        "int_out" when name == "prod" => "dim_int",
        "out" => "",
        "out_mode" => "Tensor_mode",
        "OutTensor" when name == "xlogy" => "Tensor",
        "OutScalar_Other" when name == "xlogy" => "Scalar_Other",
        "OutScalar_Self" when name == "xlogy" => "Scalar_Self",
        _ when overload.EndsWith("_out", StringComparison.Ordinal) => overload[..^4],
        _ => throw new InvalidDataException("Unknown ATen destination overload.")
    };
}
