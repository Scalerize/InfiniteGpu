using System.Collections.Frozen;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Canonical operations. A name match alone is insufficient to admit a call.</summary>
public enum OperationKind
{
    Abs, Acos, Acosh, Asin, Asinh, Atan, Atanh, Ceil, Cos, Cosh, Erf, Exp, Floor,
    Identity, Log, Neg, Reciprocal, Relu, Round, Sigmoid, Sign, Sin, Sinh, Softplus,
    Sqrt, Tan, Tanh, Not, IsNaN,
    Add, Sub, Mul, Div, Pow, Max, Min, Equal, Greater, GreaterOrEqual, Less,
    LessOrEqual, And, Or, Xor, Where, MatMul,
    ReduceSum, ReduceMean, ReduceMax, ReduceMin, ReduceProd, ReduceL1, ReduceL2,
    ReduceLogSum, ReduceLogSumExp, ReduceSumSquare,
    Softmax, LogSoftmax, Flatten, Concat, Transpose, Conv,
    Elu, HardSigmoid, HardSwish, LeakyRelu, Selu, Softsign, ThresholdedRelu, Celu, Mish, Shrink,
    IsInf, Mod, PRelu, Mean, Sum, GlobalAveragePool, GlobalMaxPool,
    Gemm, Gelu, Swish, Clip, AveragePool, MaxPool,
    LayerNormalization, RMSNormalization, BatchNormalization, Attention,
    Reshape, Squeeze, Unsqueeze, Expand, Gather, GatherElements,
    Rsqrt, Log2, Log10, Trunc, Frac,
    AddCMul, AddCDiv, Lerp,
    Deg2Rad, Rad2Deg, LogSigmoid, Sinc, Log1P, ExpM1, Logit, XLogY, XLog1PY,
    GroupNormalization, InstanceNormalization, Slice, ExpandLike,
    DepthToSpace, SpaceToDepth, ChannelShuffle,
    Shape, Size, Pad, Resize, NumericMask, NotEqual, IsFinite,
    GatherND, ScatterND, ScatterElements,
    LogAddExp, LogAddExp2, Hypot, Heaviside, FMin, FMax, ConvTranspose,
    Remainder, FloorDivide, TruncateDivide,
    ArgMax, ArgMin, Hardmax, TopK, Cast, CastLike,
    ReduceAll, ReduceAny, NaNSum, NaNMean, Variance, StandardDeviation,
    OrthogonalPolynomial, Tile, RepeatInterleave, CumSum,
    ThresholdGradient, LeakyReluGradient, HardTanhGradient, HardSigmoidGradient, HardSwishGradient,
    ShrinkGradient, SigmoidGradient, TanhGradient, SwishGradient, SoftplusGradient, MishGradient,
    EluGradient, EluResultGradient, GeluGradient, TanhGeluGradient,
    OuterProduct, AddOuterProduct, AddMatrixVector, AddBatchProduct, AddBatchSum,
    AddRelu, Threshold, ReplaceNonFinite, TensorClamp,
    AbsoluteLoss, SquaredLoss, HuberLoss, SmoothL1Loss,
    SquaredLossGradient, HuberLossGradient, SmoothL1LossGradient,
    Trilu, Einsum, SoftmaxGradient, LogSoftmaxGradient,
    Glu, GluGradient, GluTangent, Extrema, InactiveDropout,
    Diagonal, DiagonalEmbedding, DiagonalScatter, Trace, TraceGradient,
    DynamicQuantizeLinear, QuantizeLinear, DequantizeLinear, FakeQuantize, FakeQuantizeGradient,
    SlidingWindow, WindowGradient, RotaryEmbedding, Im2Col, Col2Im,
    MatMulInteger, ConvInteger, QLinearMatMul, QLinearConv,
    Stack, Roll, Rot90,
    BitwiseNot, BitwiseAnd, BitwiseOr, BitwiseXor, BitShift,
    NegativeLogLikelihoodLoss, SoftmaxCrossEntropyLoss, NegativeLogLikelihoodGradient,
    PaddingGradient,
    SafeSoftmax, MaskedSoftmax, MaskedSoftmaxGradient,
    Det, MatrixPower,
    LRN, LpNormalization, MeanVarianceNormalization, LpPool, GlobalLpPool,
    ResizeGradient, AveragePoolGradient,
    GatherGradient, GatherElementsGradient,
    GridSample, AffineGrid,
    IsIn, LayerNormalizationGradient,
    RNN, GRU, LSTM,
    AttentionProjection, SelfAttention, PadSequence, TransformerEncoderLayer,
    ConstantOfShape, EyeLike, AxisRange, OneHot,
    SliceScatter, SliceGradient, GroupNormalizationGradient,
    WeightNormalization, WeightNormalizationGradient,
    EuclideanDistance, PairwiseDistance, CosineSimilarity, DistanceMatrix, CondensedDistance,
    DistanceMatrixGradient, CondensedDistanceGradient,
    BinaryLogitsLoss, SoftMarginLoss, SoftMarginGradient, HingeEmbeddingLoss, MarginRankingLoss,
    KullbackLeiblerLoss, PoissonLoss, CosineEmbeddingLoss, TripletMarginLoss,
    CrossProduct, KroneckerProduct, BilinearProduct, MultiDot,
    ColumnNorm, SliceRenorm, Vandermonde, ActivatedGemm,
    If, Loop, Scan,
    Constant, Range, IndexedMaxPool, IndexedMaxPoolGradient, CumulativeExtrema,
    HannWindow, HammingWindow, BlackmanWindow, BartlettWindow, KaiserWindow, SearchSorted, CumProd, MaxUnpool,
    Quantile, OrderStatistics,
    Erfc, Erfcx, NormalCdf, LogNormalCdf, ReverseSequence, EmbeddingBag, EmbeddingBagGradient,
    BesselI0, BesselI1, ScaledBesselI0, ScaledBesselI1, BesselK0, BesselK1, ScaledBesselK0, ScaledBesselK1,
    BatchNormalizationGradient, InverseErf, NormalQuantile, Entropy,
    MeshGrid, FlattenDense, CartesianProduct, BlockDiagonal, ChunkConcat,
    LinearAlgebra, Fourier,
    Atan2, CopySign, SignBit, NextAfter, Ldexp, IsClose, Gcd, Lcm, Digamma, PolyGamma,
    LogGamma, MvLogGamma, GammaP, GammaQ, HurwitzZeta, AiryAi, BesselJ0, BesselJ1, BesselY0, BesselY1,
    SphericalBesselJ0, LogSigmoidGradient, LogitGradient,
    LogCumSumExp, CumProdGradient, Trapezoid, CumTrapezoid, Difference, SumToSize, CountNonZero,
    NonZeroStatic, TakeFlat, PutFlat, MaskedScatter, MaskedScatterGradient, MaskScale, ValueSelectionGradient,
    LinearSpace, LogSpace, FiniteDifference,
    MaxRoiPool, RoiAlign,
    RandomSample,
    DFT, STFT, MelWeightMatrix,
    BinaryProbabilityLoss, BinaryProbabilityGradient, LogSigmoidBuffer, PReluGradient, PReluSlopeGradient,
    TensorScatter, DeformConv, NonMaxSuppression,
    NonZero, Unique, Compress,
    Histogram, BinCount, Covariance, Correlation,
    MarginObjective, MarginGradient, MarginTargets, FractionalPool,
    BitCast,
    SegmentReduction, SegmentGradient, EmbeddingRenorm,
    ProductGradient, ConvolutionGradient, Frexp, RMSNormalizationGradient,
    GridSampleGradient, AffineGridGradient,
    GluGradientTangent, RReluGradient,
    CellUpdate, CellAdjoint,
    CtcLoss, CtcGradient, OptimizerStep, GradientScale, CombinedConvolution, ReduceXor,
    GammaGradient, DirichletGradient, SobolSequence, CounterRandom, RecurrentGradient
}

/// <summary>Index of source spellings. The adapter still verifies overload, attributes and types.</summary>
public static class OperationNames
{
    private static readonly FrozenDictionary<string, OperationKind> Names =
        Enum.GetValues<OperationKind>().Where(k => k is <= OperationKind.GatherElements or
            OperationKind.GroupNormalization or OperationKind.InstanceNormalization or OperationKind.Slice or
            OperationKind.DepthToSpace or OperationKind.SpaceToDepth or OperationKind.Shape or OperationKind.Size or
            OperationKind.Pad or OperationKind.Resize or OperationKind.ReverseSequence or OperationKind.GatherND or
            OperationKind.ScatterND or OperationKind.ScatterElements or OperationKind.ConvTranspose or
            OperationKind.ArgMax or OperationKind.ArgMin or OperationKind.Hardmax or OperationKind.TopK or
            OperationKind.Cast or OperationKind.CastLike or OperationKind.BitCast or OperationKind.Tile or
            OperationKind.CumSum or OperationKind.CumProd or OperationKind.Trilu or OperationKind.Einsum or
            OperationKind.NegativeLogLikelihoodLoss or OperationKind.SoftmaxCrossEntropyLoss or
            OperationKind.LRN or OperationKind.LpNormalization or OperationKind.MeanVarianceNormalization or
            OperationKind.LpPool or OperationKind.GlobalLpPool or OperationKind.MaxUnpool or
            OperationKind.GridSample or OperationKind.AffineGrid or OperationKind.MaxRoiPool or OperationKind.RoiAlign or
            OperationKind.Constant or OperationKind.Range or OperationKind.ConstantOfShape or OperationKind.EyeLike or OperationKind.OneHot or
            OperationKind.HannWindow or OperationKind.HammingWindow or OperationKind.BlackmanWindow or
            OperationKind.DFT or OperationKind.STFT or OperationKind.MelWeightMatrix or
            OperationKind.TensorScatter or OperationKind.DeformConv or OperationKind.NonMaxSuppression or
            OperationKind.NonZero or OperationKind.Unique or OperationKind.Compress or
            OperationKind.RNN or OperationKind.GRU or OperationKind.LSTM or
            OperationKind.If or OperationKind.Loop or OperationKind.Scan or OperationKind.Det or
            OperationKind.DynamicQuantizeLinear or
            OperationKind.QuantizeLinear or OperationKind.DequantizeLinear or OperationKind.RotaryEmbedding or OperationKind.Col2Im or
            OperationKind.MatMulInteger or OperationKind.ConvInteger or OperationKind.QLinearMatMul or OperationKind.QLinearConv or
            OperationKind.BitwiseNot or OperationKind.BitwiseAnd or OperationKind.BitwiseOr or OperationKind.BitwiseXor or OperationKind.BitShift)
            .ToFrozenDictionary(k => k.ToString(), StringComparer.Ordinal);

    public static OperationKind? Onnx(string domain, string name)
    {
        if (domain is not ("" or "ai.onnx")) return null;
        if (name is "RandomNormal" or "RandomUniform" or "RandomNormalLike" or "RandomUniformLike" or
            "Bernoulli" or "Multinomial") return OperationKind.RandomSample;
        if (name == "Dropout") return OperationKind.InactiveDropout;
        if (name == "Split") return OperationKind.Slice;
        if (name == "Upsample") return OperationKind.Resize;
        if (name == "CenterCropPad") return OperationKind.Pad;
        return Names.TryGetValue(name == "Scatter" ? "ScatterElements" : name, out var op) ? op : null;
    }

    public static OperationKind? Torch(string name) => name switch
    {
        "abs" or "absolute" => OperationKind.Abs,
        "acos" or "arccos" => OperationKind.Acos,
        "acosh" or "arccosh" => OperationKind.Acosh,
        "asin" or "arcsin" => OperationKind.Asin,
        "asinh" or "arcsinh" => OperationKind.Asinh,
        "atan" or "arctan" => OperationKind.Atan,
        "atanh" or "arctanh" => OperationKind.Atanh,
        "ceil" => OperationKind.Ceil, "cos" => OperationKind.Cos, "cosh" => OperationKind.Cosh,
        "erf" => OperationKind.Erf, "exp" => OperationKind.Exp, "floor" => OperationKind.Floor,
        "log" => OperationKind.Log, "neg" or "negative" => OperationKind.Neg,
        "reciprocal" => OperationKind.Reciprocal, "relu" => OperationKind.Relu,
        "round" => OperationKind.Round, "sigmoid" => OperationKind.Sigmoid,
        "sign" => OperationKind.Sign, "sin" => OperationKind.Sin, "sinh" => OperationKind.Sinh,
        "sqrt" => OperationKind.Sqrt, "tan" => OperationKind.Tan, "tanh" => OperationKind.Tanh,
        "rsqrt" => OperationKind.Rsqrt, "log2" => OperationKind.Log2, "log10" => OperationKind.Log10,
        "addcmul" => OperationKind.AddCMul, "addcdiv" => OperationKind.AddCDiv, "lerp" => OperationKind.Lerp,
        "deg2rad" => OperationKind.Deg2Rad, "rad2deg" => OperationKind.Rad2Deg,
        "log_sigmoid" => OperationKind.LogSigmoid, "sinc" or "special_sinc" => OperationKind.Sinc,
        "logit" or "special_logit" => OperationKind.Logit,
        "special_modified_bessel_k0" => OperationKind.BesselK0,
        "special_modified_bessel_k1" => OperationKind.BesselK1,
        "special_scaled_modified_bessel_k0" => OperationKind.ScaledBesselK0,
        "special_scaled_modified_bessel_k1" => OperationKind.ScaledBesselK1,
        "native_batch_norm" or "_native_batch_norm_legit" or "_native_batch_norm_legit_functional" => OperationKind.BatchNormalization,
        "_fused_rms_norm" => OperationKind.RMSNormalization,
        "_fused_rms_norm_backward" => OperationKind.RMSNormalizationGradient,
        "native_batch_norm_backward" => OperationKind.BatchNormalizationGradient,
        "i0" or "special_i0" or "special_modified_bessel_i0" => OperationKind.BesselI0,
        "special_i1" or "special_modified_bessel_i1" => OperationKind.BesselI1,
        "special_i0e" => OperationKind.ScaledBesselI0,
        "special_i1e" => OperationKind.ScaledBesselI1,
        "erfinv" or "special_erfinv" => OperationKind.InverseErf,
        "special_ndtri" => OperationKind.NormalQuantile,
        "special_entr" => OperationKind.Entropy,
        "erfc" or "special_erfc" => OperationKind.Erfc,
        "special_erfcx" => OperationKind.Erfcx,
        "special_ndtr" => OperationKind.NormalCdf,
        "special_log_ndtr" => OperationKind.LogNormalCdf,
        "log1p" or "special_log1p" => OperationKind.Log1P,
        "expm1" or "special_expm1" => OperationKind.ExpM1,
        "xlogy" or "special_xlogy" => OperationKind.XLogY, "special_xlog1py" => OperationKind.XLog1PY,
        "trunc" or "fix" => OperationKind.Trunc, "frac" => OperationKind.Frac,
        "ne" or "not_equal" => OperationKind.NotEqual, "isfinite" => OperationKind.IsFinite,
        "isposinf" or "isneginf" => OperationKind.IsInf,
        "logaddexp" => OperationKind.LogAddExp, "logaddexp2" => OperationKind.LogAddExp2,
        "hypot" => OperationKind.Hypot, "heaviside" => OperationKind.Heaviside,
        "fmin" => OperationKind.FMin, "fmax" => OperationKind.FMax,
        "remainder" => OperationKind.Remainder, "floor_divide" => OperationKind.FloorDivide,
        "logical_not" => OperationKind.Not, "isnan" => OperationKind.IsNaN,
        "add" => OperationKind.Add, "sub" or "subtract" => OperationKind.Sub,
        "mul" or "multiply" => OperationKind.Mul, "div" or "divide" or "true_divide" => OperationKind.Div,
        "pow" => OperationKind.Pow, "maximum" => OperationKind.Max, "minimum" => OperationKind.Min,
        "eq" => OperationKind.Equal, "gt" or "greater" => OperationKind.Greater,
        "ge" or "greater_equal" => OperationKind.GreaterOrEqual,
        "lt" or "less" => OperationKind.Less, "le" or "less_equal" => OperationKind.LessOrEqual,
        "logical_and" => OperationKind.And, "logical_or" => OperationKind.Or, "logical_xor" => OperationKind.Xor,
        "where" => OperationKind.Where, "matmul" or "mm" or "bmm" => OperationKind.MatMul,
        "sum" => OperationKind.ReduceSum, "mean" => OperationKind.ReduceMean,
        "amax" => OperationKind.ReduceMax, "amin" => OperationKind.ReduceMin,
        "aminmax" or "_aminmax" => OperationKind.Extrema,
        "argmax" => OperationKind.ArgMax, "argmin" => OperationKind.ArgMin,
        "all" or "_is_all_true" => OperationKind.ReduceAll, "any" or "_is_any_true" => OperationKind.ReduceAny,
        "nansum" => OperationKind.NaNSum, "nanmean" => OperationKind.NaNMean,
        "var" or "var_mean" => OperationKind.Variance, "std" or "std_mean" => OperationKind.StandardDeviation,
        "topk" or "sort" or "argsort" => OperationKind.TopK,
        "_cast_Long" or "_cast_Float" or "_to_copy" => OperationKind.Cast,
        "type_as" => OperationKind.CastLike,
        "prod" => OperationKind.ReduceProd, "logsumexp" => OperationKind.ReduceLogSumExp,
        "softmax" or "_softmax" => OperationKind.Softmax,
        "log_softmax" or "_log_softmax" => OperationKind.LogSoftmax,
        "stack" or "_stack" => OperationKind.Stack,
        "roll" => OperationKind.Roll, "rot90" => OperationKind.Rot90,
        "cat" or "concat" or "concatenate" => OperationKind.Concat,
        "permute" => OperationKind.Transpose,
        "conv1d" or "conv2d" or "conv3d" or "convolution" => OperationKind.Conv,
        "conv_transpose1d" or "conv_transpose2d" or "conv_transpose3d" or
            "slow_conv_transpose2d" or "slow_conv_transpose3d" => OperationKind.ConvTranspose,
        "elu" => OperationKind.Elu, "celu" => OperationKind.Celu, "selu" => OperationKind.Selu,
        "hardsigmoid" => OperationKind.HardSigmoid, "hardswish" => OperationKind.HardSwish,
        "leaky_relu" => OperationKind.LeakyRelu, "mish" => OperationKind.Mish,
        "hardshrink" or "softshrink" => OperationKind.Shrink,
        "isinf" => OperationKind.IsInf, "fmod" => OperationKind.Mod, "prelu" => OperationKind.PRelu,
        "linear" or "addmm" => OperationKind.Gemm,
        "_embedding_bag_backward" or "_embedding_bag_dense_backward" or
            "_embedding_bag_per_sample_weights_backward" => OperationKind.EmbeddingBagGradient,
        "embedding_bag" or "_embedding_bag" or "_embedding_bag_forward_only" => OperationKind.EmbeddingBag,
        "median" or "nanmedian" => OperationKind.Quantile,
        "kthvalue" => OperationKind.OrderStatistics,
        "quantile" or "nanquantile" => OperationKind.Quantile,
        "max_unpool2d" or "max_unpool3d" => OperationKind.MaxUnpool,
        "bucketize" or "searchsorted" => OperationKind.SearchSorted,
        "cummax" or "cummin" => OperationKind.CumulativeExtrema,
        "cummaxmin_backward" => OperationKind.GatherElementsGradient,
        "adaptive_max_pool2d_backward" or "adaptive_max_pool3d_backward" or
        "max_pool2d_with_indices_backward" or "max_pool3d_with_indices_backward" or
        "max_pool2d_backward" => OperationKind.IndexedMaxPoolGradient,
        "adaptive_max_pool1d" or "adaptive_max_pool2d" or "adaptive_max_pool3d" or
        "max_pool1d_with_indices" or "max_pool2d_with_indices" or "max_pool3d_with_indices" => OperationKind.IndexedMaxPool,
        "_addmm_activation" => OperationKind.ActivatedGemm,
        "det" or "linalg_det" => OperationKind.Det,
        "matrix_power" or "linalg_matrix_power" => OperationKind.MatrixPower,
        "ger" or "outer" => OperationKind.OuterProduct,
        "addr" => OperationKind.AddOuterProduct,
        "addmv" => OperationKind.AddMatrixVector,
        "baddbmm" => OperationKind.AddBatchProduct,
        "addbmm" => OperationKind.AddBatchSum,
        "gelu" => OperationKind.Gelu, "silu" => OperationKind.Swish,
        "clamp" or "clip" or "hardtanh" or "relu6" => OperationKind.Clip,
        "_add_relu" => OperationKind.AddRelu,
        "threshold" => OperationKind.Threshold,
        "nan_to_num" => OperationKind.ReplaceNonFinite,
        "ctc_loss" or "_ctc_loss" => OperationKind.CtcLoss,
        "_ctc_loss_backward" => OperationKind.CtcGradient,
        "binary_cross_entropy_with_logits" => OperationKind.BinaryLogitsLoss,
        "soft_margin_loss" => OperationKind.SoftMarginLoss,
        "soft_margin_loss_backward" => OperationKind.SoftMarginGradient,
        "hinge_embedding_loss" => OperationKind.HingeEmbeddingLoss,
        "margin_ranking_loss" => OperationKind.MarginRankingLoss,
        "kl_div" => OperationKind.KullbackLeiblerLoss,
        "poisson_nll_loss" => OperationKind.PoissonLoss,
        "cosine_embedding_loss" => OperationKind.CosineEmbeddingLoss,
        "triplet_margin_loss" => OperationKind.TripletMarginLoss,
        "l1_loss" => OperationKind.AbsoluteLoss,
        "mse_loss" => OperationKind.SquaredLoss,
        "huber_loss" => OperationKind.HuberLoss,
        "smooth_l1_loss" => OperationKind.SmoothL1Loss,
        "mse_loss_backward" => OperationKind.SquaredLossGradient,
        "huber_loss_backward" => OperationKind.HuberLossGradient,
        "smooth_l1_loss_backward" => OperationKind.SmoothL1LossGradient,
        "clamp_min" => OperationKind.Max, "clamp_max" => OperationKind.Min,
        "avg_pool2d_backward" or "avg_pool3d_backward" or "_adaptive_avg_pool2d_backward" or
            "_adaptive_avg_pool3d_backward" or "adaptive_avg_pool3d_backward" => OperationKind.AveragePoolGradient,
        "avg_pool1d" or "avg_pool2d" or "avg_pool3d" => OperationKind.AveragePool,
        "max_pool1d" or "max_pool2d" or "max_pool3d" => OperationKind.MaxPool,
        "layer_norm" or "native_layer_norm" => OperationKind.LayerNormalization, "rms_norm" => OperationKind.RMSNormalization,
        "group_norm" => OperationKind.GroupNormalization, "instance_norm" => OperationKind.InstanceNormalization,
        "slice" or "slice_copy" or "narrow" or "narrow_copy" or "select" or "select_copy" or
            "flip" or "fliplr" or "flipud" => OperationKind.Slice,
        "masked_fill" or "masked_fill_" => OperationKind.Where,
        "take_along_dim" => OperationKind.GatherElements,
        "copy" or "copy_" or "fill" or "fill_" or "zero" or "zero_" or
            "zeros_like" or "ones_like" or "full_like" => OperationKind.ExpandLike,
            "new_ones" or "new_zeros" or "new_full" => OperationKind.ConstantOfShape,
        "arange" or "range" => OperationKind.Range,
        "_list_to_tensor" => OperationKind.Constant,
        "hann_window" => OperationKind.HannWindow,
        "hamming_window" => OperationKind.HammingWindow,
        "blackman_window" => OperationKind.BlackmanWindow,
        "bartlett_window" => OperationKind.BartlettWindow,
        "kaiser_window" => OperationKind.KaiserWindow,
            "_shape_as_tensor" => OperationKind.Shape,
            "_dim_arange" => OperationKind.AxisRange,
            "one_hot" => OperationKind.OneHot,
            "_neg_view_copy" => OperationKind.Neg,
            "view_as" or "reshape_as" => OperationKind.Reshape,
            "expand_as" => OperationKind.Expand,
        "pixel_shuffle" => OperationKind.DepthToSpace,
        "upsample_nearest1d" or "upsample_nearest2d" or "upsample_nearest3d" or
            "_upsample_nearest_exact1d" or "_upsample_nearest_exact2d" or "_upsample_nearest_exact3d" or
            "upsample_linear1d" or "upsample_bilinear2d" or "upsample_trilinear3d" or
            "upsample_bicubic2d" or "_upsample_bilinear2d_aa" or "_upsample_bicubic2d_aa" =>
            OperationKind.Resize,
        "upsample_nearest1d_backward" or "upsample_nearest2d_backward" or "upsample_nearest3d_backward" or
            "_upsample_nearest_exact1d_backward" or "_upsample_nearest_exact2d_backward" or
            "_upsample_nearest_exact3d_backward" or "upsample_linear1d_backward" or
            "upsample_bilinear2d_backward" or "upsample_trilinear3d_backward" or "upsample_bicubic2d_backward" or
            "_upsample_bilinear2d_aa_backward" or "_upsample_bicubic2d_aa_backward" => OperationKind.ResizeGradient,
        "pixel_unshuffle" => OperationKind.SpaceToDepth,
        "channel_shuffle" or "native_channel_shuffle" => OperationKind.ChannelShuffle,
        "reflection_pad1d_backward" or "reflection_pad2d_backward" or "reflection_pad3d_backward" or
            "replication_pad1d_backward" or "replication_pad2d_backward" or "replication_pad3d_backward" =>
            OperationKind.PaddingGradient,
        "pad" or "_pad_enum" or "_pad_circular" or "constant_pad_nd" or
            "reflection_pad1d" or "reflection_pad2d" or "reflection_pad3d" or
            "replication_pad1d" or "replication_pad2d" or "replication_pad3d" => OperationKind.Pad,
        "batch_norm" => OperationKind.BatchNormalization,
        "_thnn_fused_gru_cell" or "_thnn_fused_lstm_cell" => OperationKind.CellUpdate,
        "_thnn_fused_gru_cell_backward" or "_thnn_fused_lstm_cell_backward" or
            "_thnn_fused_lstm_cell_backward_impl" or "_thnn_differentiable_gru_cell_backward" or
            "_thnn_differentiable_lstm_cell_backward" => OperationKind.CellAdjoint,
        "scaled_dot_product_attention" or "_scaled_dot_product_attention_math" or
            "_scaled_dot_product_flash_attention_for_cpu" or "_scaled_dot_product_flash_attention_for_cpu_backward" => OperationKind.Attention,
        "reshape" or "_reshape_copy" or "view" or "view_copy" or "unflatten" => OperationKind.Reshape,
        "squeeze" or "squeeze_copy" => OperationKind.Squeeze,
        "unsqueeze" or "unsqueeze_copy" => OperationKind.Unsqueeze,
        "expand" or "expand_copy" => OperationKind.Expand,
        "tile" or "repeat" => OperationKind.Tile,
        "cumsum" => OperationKind.CumSum,
        "cumprod" => OperationKind.CumProd,
        "triu" or "tril" => OperationKind.Trilu,
        "fake_quantize_per_tensor_affine" => OperationKind.FakeQuantize,
        "fake_quantize_per_tensor_affine_cachemask_backward" or
            "fake_quantize_per_channel_affine_cachemask_backward" => OperationKind.FakeQuantizeGradient,
        "_safe_softmax" => OperationKind.SafeSoftmax,
        "_masked_softmax" => OperationKind.MaskedSoftmax,
        "_masked_softmax_backward" => OperationKind.MaskedSoftmaxGradient,
        "_softmax_backward_data" => OperationKind.SoftmaxGradient,
        "_log_softmax_backward_data" => OperationKind.LogSoftmaxGradient,
        "cross_entropy_loss" => OperationKind.SoftmaxCrossEntropyLoss,
        "nll_loss" or "nll_loss2d" or "nll_loss_nd" or "nll_loss_forward" or
            "nll_loss2d_forward" => OperationKind.NegativeLogLikelihoodLoss,
        "nll_loss_backward" or "nll_loss2d_backward" => OperationKind.NegativeLogLikelihoodGradient,
        "im2col" => OperationKind.Im2Col, "col2im" => OperationKind.Col2Im,
        "grid_sampler" or "grid_sampler_2d" or "grid_sampler_3d" or "_grid_sampler_2d_cpu_fallback" => OperationKind.GridSample,
        "grid_sampler_2d_backward" or "grid_sampler_3d_backward" or "_grid_sampler_2d_cpu_fallback_backward" =>
            OperationKind.GridSampleGradient,
        "affine_grid_generator_backward" => OperationKind.AffineGridGradient,
        "affine_grid_generator" => OperationKind.AffineGrid,
        "unfold" or "unfold_copy" => OperationKind.SlidingWindow,
        "unfold_backward" => OperationKind.WindowGradient,
        "diag" or "diagonal" or "diagonal_copy" or "linalg_diagonal" => OperationKind.Diagonal,
        "diag_embed" or "diagonal_backward" => OperationKind.DiagonalEmbedding,
        "diagonal_scatter" => OperationKind.DiagonalScatter,
        "trace" => OperationKind.Trace, "trace_backward" => OperationKind.TraceGradient,
        "dropout" or "feature_dropout" or "alpha_dropout" or "feature_alpha_dropout" => OperationKind.InactiveDropout,
        "glu" => OperationKind.Glu,
        "glu_backward" => OperationKind.GluGradient,
        "glu_backward_jvp" => OperationKind.GluGradientTangent,
        "rrelu_with_noise_backward" => OperationKind.RReluGradient,
        "glu_jvp" => OperationKind.GluTangent,
        "einsum" or "tensordot" => OperationKind.Einsum,
        "cross" or "linalg_cross" => OperationKind.CrossProduct,
        "kron" => OperationKind.KroneckerProduct,
        "bilinear" => OperationKind.BilinearProduct,
        "chain_matmul" or "linalg_multi_dot" => OperationKind.MultiDot,
        "renorm" => OperationKind.SliceRenorm,
        "vander" or "linalg_vander" => OperationKind.Vandermonde,
        "threshold_backward" => OperationKind.ThresholdGradient,
        "leaky_relu_backward" => OperationKind.LeakyReluGradient,
        "hardtanh_backward" => OperationKind.HardTanhGradient,
        "hardsigmoid_backward" => OperationKind.HardSigmoidGradient,
        "hardswish_backward" => OperationKind.HardSwishGradient,
        "hardshrink_backward" or "softshrink_backward" => OperationKind.ShrinkGradient,
        "sigmoid_backward" => OperationKind.SigmoidGradient,
        "tanh_backward" => OperationKind.TanhGradient,
        "silu_backward" => OperationKind.SwishGradient,
        "softplus_backward" => OperationKind.SoftplusGradient,
        "mish_backward" => OperationKind.MishGradient,
        "elu_backward" => OperationKind.EluGradient,
        "gelu_backward" => OperationKind.GeluGradient,
        "repeat_interleave" => OperationKind.RepeatInterleave,
        "index_select" or "embedding" => OperationKind.Gather,
        "index_select_backward" or "embedding_backward" or "embedding_dense_backward" => OperationKind.GatherGradient,
        "gather_backward" => OperationKind.GatherElementsGradient,
        "isin" => OperationKind.IsIn,
        "rnn_relu" or "rnn_tanh" or "rnn_relu_cell" or "rnn_tanh_cell" => OperationKind.RNN,
        "gru" or "gru_cell" => OperationKind.GRU,
        "lstm" or "lstm_cell" => OperationKind.LSTM,
        "native_layer_norm_backward" => OperationKind.LayerNormalizationGradient,
        "_transform_bias_rescale_qkv" => OperationKind.AttentionProjection,
        "_native_multi_head_attention" => OperationKind.SelfAttention,
        "pad_sequence" => OperationKind.PadSequence,
        "_transformer_encoder_layer_fwd" => OperationKind.TransformerEncoderLayer,
        "slice_scatter" or "select_scatter" => OperationKind.SliceScatter,
        "slice_backward" or "select_backward" => OperationKind.SliceGradient,
        "native_group_norm" => OperationKind.GroupNormalization,
        "native_group_norm_backward" => OperationKind.GroupNormalizationGradient,
        "_weight_norm" or "_weight_norm_interface" => OperationKind.WeightNormalization,
        "_weight_norm_interface_backward" or "_weight_norm_differentiable_backward" => OperationKind.WeightNormalizationGradient,
        "norm_except_dim" => OperationKind.ReduceL2,
        "dist" => OperationKind.EuclideanDistance,
        "pairwise_distance" => OperationKind.PairwiseDistance,
        "cosine_similarity" => OperationKind.CosineSimilarity,
        "cdist" or "_cdist_forward" or "_euclidean_dist" => OperationKind.DistanceMatrix,
        "pdist" or "_pdist_forward" => OperationKind.CondensedDistance,
        "_cdist_backward" => OperationKind.DistanceMatrixGradient,
        "_pdist_backward" => OperationKind.CondensedDistanceGradient,
        "gather" => OperationKind.GatherElements,
        _ => null
    };
}
