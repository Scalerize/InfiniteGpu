using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class RegionEncoding
{
    private static void RegisterLayers(Dictionary<Type, Entry> entries)
    {
        Add<ActivatedProduct>(entries, 1,
            static (w, x) => { w.Put(x.UseGelu); w.Put(x.Product.Alpha); w.Put(x.Product.Beta); },
            static r => new ActivatedProduct(r.Boolean(), r.Single(), r.Single()));
        Add<ActivationGradient>(entries, 2,
            static (w, x) => { w.Choice(x.Kind); w.Maybe(x.AlphaParameter); w.Maybe(x.BetaParameter); },
            static r => new ActivationGradient(r.Choice<OperationKind>(), r.OptionalFloat(), r.OptionalFloat()));
        Add<ActivationOperation>(entries, 3,
            static (w, x) => { w.Choice(x.Kind); w.Maybe(x.Alpha); w.Maybe(x.Beta); },
            static r => new ActivationOperation(r.Choice<OperationKind>(), r.OptionalFloat(), r.OptionalFloat()));
        Add<AffineProduct>(entries, 5,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Alpha); w.Put(x.Beta); },
            static r => new AffineProduct(r.Choice<OperationKind>(), r.Single(), r.Single()));
        Add<Attention>(entries, 6,
            static (w, x) => { w.Put(x.Causal); w.Maybe(x.Scale); w.Put(x.Masked); w.Put(x.PadShortMask);
                w.Put(x.SoftCap); w.Put(x.HasPast); w.Maybe(x.QueryHeads); w.Maybe(x.KeyHeads);
                w.Put(x.ReturnWeights); },
            static r => { var op = new Attention(r.Boolean(), r.OptionalFloat(), r.Boolean(), r.Boolean(),
                r.Single(), r.Boolean(), r.OptionalInt(), r.OptionalInt());
                return r.Boolean() ? op.Weights() : op; });
        Add<AttentionResult>(entries, 135,
            static (w, x) => { w.Operation(x.Layer); w.Put(x.Projection); w.Put(x.Backward); w.Choice(x.Layout); },
            static r => new AttentionResult(r.Nested<Attention>() ?? throw Invalid(), r.Int(), r.Boolean(),
                r.Choice<AttentionResultLayoutKind>()));
        Add<AveragePoolAdjoint>(entries, 7,
            static (w, x) => { w.Put(x.SpatialRank); w.Operation(x.Windows); },
            static r => new AveragePoolAdjoint(r.Int(), r.Nested<Pooling>()));
        Add<ChannelNormalization>(entries, 14,
            static (w, x) => { w.Choice(x.Kind); w.Maybe(x.Groups); w.Put(x.Epsilon); w.Put(x.Projection); },
            static r => new ChannelNormalization(r.Choice<OperationKind>(), r.OptionalLong(), r.Single()).Project(r.Int()));
        Add<ClassIndexLoss>(entries, 17,
            static (w, x) => { w.Choice(x.Kind); w.Choice(x.Reduction); w.Maybe(x.IgnoreIndex); w.Put(x.Weighted);
                w.Put(x.ReturnWeight); w.Put(x.NegativeIgnoredZero); },
            static r => new ClassIndexLoss(r.Choice<OperationKind>(), r.Choice<LossReduction>(), r.OptionalLong(),
                r.Boolean(), r.Boolean(), r.Boolean()));
        Add<ColumnNorm>(entries, 18,
            static (w, x) => { w.Put(x.Rows); w.Put(x.Columns); w.Put(x.Minimum); w.Put(x.KeepDimensions); },
            static r => new ColumnNorm(r.Long(), r.Long(), r.Boolean(), r.Boolean()));
        Add<CumulativeProduct>(entries, 21,
            static (w, x) => { w.Put(x.Axis); w.Put(x.Exclusive); w.Put(x.Reverse); w.Put(x.Wide); },
            static r => new CumulativeProduct(r.Long(), r.Boolean(), r.Boolean(), r.Boolean()));
        Add<DeformableConvolution>(entries, 23,
            static (w, x) => { w.Operation(x.Filter); w.Put(x.OffsetGroups); w.Put(x.Modulated); },
            static r => new DeformableConvolution(r.Nested<Convolution>() ?? throw Invalid(), r.Int(), r.Boolean()));
        Add<EmbeddingBag>(entries, 27,
            static (w, x) => { w.Put(x.IncludeLastOffset); w.Put(x.Projection); },
            static r => new EmbeddingBag(r.Boolean(), r.Int()));
        Add<EmbeddingBagAdjoint>(entries, 28,
            static (w, x) => { w.Maybe((long?)x.Rows); w.Put(x.HasOffsets); },
            static r => new EmbeddingBagAdjoint(r.OptionalLong(), r.Boolean()));
        Add<GatedLinearUnit>(entries, 33,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Axis); },
            static r => new GatedLinearUnit(r.Choice<OperationKind>(), r.Long()));
        Add<Gelu>(entries, 35,
            static (w, x) => { w.Put(x.Approximate); },
            static r => new Gelu(r.Boolean()));
        Add<GroupNormAdjoint>(entries, 39,
            static (w, x) => { w.Put(x.Groups); w.Put(x.Projection); },
            static r => new GroupNormAdjoint(r.Long(), r.Int()));
        Add<InactiveDropout>(entries, 40,
            static (w, x) => { w.Put(x.Probability); },
            static r => new InactiveDropout(r.Double()));
        Add<IndexedPoolAdjoint>(entries, 41,
            static (w, x) => { w.Operation(x.Positions); },
            static r => new IndexedPoolAdjoint(r.Nested<IndexedPooling>() ?? throw Invalid()));
        Add<LayerNormAdjoint>(entries, 43,
            static (w, x) => { w.Put(x.TrailingRank); w.Put(x.Projection); w.Put(x.Rms); },
            static r => new LayerNormAdjoint(r.Int(), r.Int(), r.Boolean()));
        Add<LocalResponseNormalization>(entries, 45,
            static (w, x) => { w.Put(x.Size); w.Put(x.Alpha); w.Put(x.Beta); w.Put(x.Bias); },
            static r => new LocalResponseNormalization(r.Long(), r.Single(), r.Single(), r.Single()));
        Add<LpNormalization>(entries, 47,
            static (w, x) => { w.Put(x.Axis); w.Put(x.Order); },
            static r => new LpNormalization(r.Long(), r.Long()));
        Add<MaskedNormalization>(entries, 48,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Axis); },
            static r => new MaskedNormalization(r.Choice<OperationKind>(), r.Long()));
        Add<MeanVarianceNormalization>(entries, 51,
            static (w, x) => { w.Longs(x.Axes); },
            static r => new MeanVarianceNormalization(r.Longs()));
        Add<Normalization>(entries, 55,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.Axis); w.Put(x.Epsilon); w.Put(x.HasBias);
                w.Put(x.HasScale); w.Put(x.Projection); },
            static r => new Normalization(r.Choice<OperationKind>(), r.Long(), r.Single(), r.Boolean(), r.Boolean()).Project(r.Int()));
        Add<PackedAttentionProjection>(entries, 59,
            static (w, x) => { w.Put((long)x.Heads); w.Put(x.Projection); },
            static r => new PackedAttentionProjection(r.Long(), r.Int()));
        Add<ProjectedSelfAttention>(entries, 62,
            static (w, x) => { w.Put((long)x.Width); w.Put((long)x.Heads); w.Put(x.AverageWeights);
                w.Put(x.ReturnWeights); },
            static r => { var op = new ProjectedSelfAttention(r.Long(), r.Long(), r.Boolean());
                return r.Boolean() ? op.Weights() : op; });
        Add<QuantizedProduct>(entries, 64,
            static (w, x) => { w.Choice(x.Kind); w.Operation(x.Window); w.Put(x.LeftZero); w.Put(x.RightZero); },
            static r => new QuantizedProduct(r.Choice<OperationKind>(), r.Nested<Convolution>(), r.Boolean(),
                r.Boolean()));
        Add<BatchStage>(entries, 139,
            static (w, x) => { w.Choice(x.Function); w.Put(x.Projection); w.Put(x.Epsilon); w.Put(x.Count); },
            static r => new BatchStage(r.Choice<BatchFunction>(), r.Int(), r.Single(), r.Int()));
        Add<OptimizerProjection>(entries, 140,
            static (w, x) =>
            {
                w.Choice(x.Family); w.Put(x.Projection); w.Put(x.TensorRate); w.Put(x.Rate);
                w.Put(x.WeightDecay); w.Put(x.Momentum); w.Put(x.Dampening); w.Put(x.Epsilon);
                w.Put(x.Maximize); w.Put(x.FirstStep); w.Put(x.Nesterov);
                w.Put(x.Beta1); w.Put(x.Beta2); w.Put(x.RateDecay);
            },
            static r => new OptimizerProjection(r.Choice<OptimizerFamily>(), r.Int(), r.Boolean(), r.Single(),
                r.Single(), r.Single(), r.Single(), r.Single(), r.Boolean(), r.Boolean(), r.Boolean(),
                r.Single(), r.Single(), r.Single()));
        Add<RecurrentAdjoint>(entries, 143,
            static (w, x) => w.Put(x.Projection),
            static r => new RecurrentAdjoint(r.Int()));
        Add<GradientScale>(entries, 141,
            static (w, x) => { w.Choice(x.Stage); w.Put(x.Growth); w.Put(x.Backoff); w.Put(x.Interval); },
            static r => new GradientScale(r.Choice<GradientScaleStage>(), r.Single(), r.Single(), r.Int()));
        Add<RecurrentCellStep>(entries, 138,
            static (w, x) => { w.Choice(x.Variant); w.Put(x.Projection); },
            static r => new RecurrentCellStep(r.Choice<CellVariant>(), r.Int()));
        Add<RecurrentLayer>(entries, 68,
            static (w, x) => { w.Choice(x.Kind); w.Put(x.HiddenSize); w.Ports(x.Ports); w.Choice(x.Direction);
                w.Put(x.BatchFirst); w.Choice(x.Output); w.Choice(x.Layout); w.Put(x.Layers); w.Put(x.Relu);
                w.Put(x.LinearBeforeReset); w.Put(x.CoupleInputForget); w.Maybe(x.Clip); w.Put(x.HalfWeights); },
            static r => new RecurrentLayer(r.Choice<OperationKind>(), r.Int(), r.Ports(),
                r.Choice<RecurrentDirection>(), r.Boolean(), r.Choice<RecurrentOutput>(),
                r.Choice<RecurrentLayout>(), r.Int(), r.Boolean(), r.Boolean(), r.Boolean(), r.OptionalFloat(), r.Boolean()));
        Add<RegressionLoss>(entries, 70,
            static (w, x) => { w.Choice(x.Kind); w.Choice(x.Reduction); w.Put(x.Transition); },
            static r => new RegressionLoss(r.Choice<OperationKind>(), r.Choice<LossReduction>(), r.Single()));
        Add<ResizeAdjoint>(entries, 71,
            static (w, x) => { w.Operation(x.Forward); w.Longs(x.InputShape); },
            static r => new ResizeAdjoint(r.Nested<ResizeOperation>() ?? throw Invalid(), r.Longs()));
        Add<RotaryEmbedding>(entries, 72,
            static (w, x) => { w.Put(x.Indexed); w.Put(x.Interleaved); w.Put(x.Channels); w.Maybe(x.Heads); },
            static r => new RotaryEmbedding(r.Boolean(), r.Boolean(), r.Int(), r.OptionalInt()));
        Add<SampleLoss>(entries, 74,
            static (w, x) => { w.Choice(x.Kind); w.Choice(x.Reduction); w.Put(x.Margin); w.Put(x.Epsilon);
                w.Put(x.LogTarget); w.Put(x.LogInput); w.Put(x.Full); w.Put(x.Swap); },
            static r => new SampleLoss(r.Choice<OperationKind>(), r.Choice<LossReduction>(), r.Single(), r.Single(),
                r.Boolean(), r.Boolean(), r.Boolean(), r.Boolean()));
        Add<Swish>(entries, 89,
            static (w, x) => { w.Put(x.Alpha); },
            static r => new Swish(r.Single()));
        Add<TransformerEncoder>(entries, 98,
            static (w, x) => { w.Put((long)x.Attention.Width); w.Put((long)x.Attention.Heads); w.Put(x.UseGelu);
                w.Put(x.NormFirst); w.Put(x.Norm.Epsilon); },
            static r => new TransformerEncoder(r.Long(), r.Long(), r.Boolean(), r.Boolean(), r.Single()));
        Add<WeightScaling>(entries, 103,
            static (w, x) => { w.Put(x.Axis); w.Put(x.Projection); w.Put(x.Reverse); },
            static r => new WeightScaling(r.Long(), r.Int(), r.Boolean()));
    }
}
