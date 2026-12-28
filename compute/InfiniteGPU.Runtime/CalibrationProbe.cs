using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly record struct ProbeKind(OperationKind Operation, ScalarType Type, ScalarType Output = ScalarType.Unknown,
    bool Wide = false)
{
    internal AverageMode Average { get; init; }
    internal LookupMode Lookup { get; init; }
    internal ResizeSampling Sampling { get; init; }
    internal bool ShrinkingFilter { get; init; }
    internal bool NonuniformAxis { get; init; }
    internal int EdgeOrder { get; init; }
    internal int SpatialRank { get; init; }
    internal bool ReturnMean { get; init; }
    internal bool ReturnWeights { get; init; }
    internal AttentionResult? AttentionProjection { get; init; }
    internal int Combination { get; init; }
    internal GradientScaleStage? ScaleStage { get; init; }
    internal OptimizerFamily? Update { get; init; }
    internal bool TensorRate { get; init; }
    internal RecurrentCellStep? CellProjection { get; init; }
    internal BatchFunction? BatchPhase { get; init; }
    internal SobolStep? Sobol { get; init; }
    internal CtcPort? Alignment { get; init; }
    internal int NormalizationPort { get; init; }
    internal bool UsesNoise { get; init; }
    internal QuantizedPort QuantizedOutput { get; init; }
    internal bool UnitScale { get; init; }
    internal bool LastChannel { get; init; }
    internal bool LeadingAxis { get; init; }
    internal bool BilinearBias { get; init; }
    internal bool AdaptiveWindow { get; init; }
    internal bool ReplayPool { get; init; }
    internal bool SequenceProjection { get; init; }
    internal bool MinimumPrefix { get; init; }
    internal bool OffsetMetric { get; init; }
    internal bool ProductMetric { get; init; }
    internal bool KeepMetricAxis { get; init; }
    internal int QkvPort { get; init; }
    internal bool AverageHeads { get; init; }
    internal bool UseGelu { get; init; }
    internal bool NormFirst { get; init; }
    internal bool BatchFirst { get; init; }
    internal bool LeftPadding { get; init; }
    internal bool SingleRow { get; init; }
    internal bool SampleWeights { get; init; }
    internal bool HasBagOffsets { get; init; }
    internal int BagPort { get; init; }
    internal bool IncludeLastOffset { get; init; }
    internal bool TrainingBatch { get; init; }
    internal bool BatchUpdates { get; init; }
    internal bool OrderIndices { get; init; }
    internal bool Kth { get; init; }
    internal bool FrequencyMode { get; init; }
    internal bool TensorLengths { get; init; }
    internal bool ExponentComponent { get; init; }
    internal bool IgnoreNaN { get; init; }
    internal QuantileInterpolation QuantileMethod { get; init; }
    internal bool ChannelIndices { get; init; }
    internal bool UpperBound { get; init; }
    internal bool Invert { get; init; }
    internal bool Overlap { get; init; }
    internal PatchProbe Patch { get; init; }
    internal GridProbe Grid { get; init; }
    internal bool GridCoordinates { get; init; }
    internal RoiProbe Roi { get; init; }
    internal SpectralProbe Spectrum { get; init; }
    internal CacheProbe Cache { get; init; }
    internal DeformableProbe Deformation { get; init; }
    internal RecurrentProbe Recurrence { get; init; }
    internal BorderMode Border { get; init; }
    internal SampleLossProbe SampleObjective { get; init; }
    internal ClassLossProbe ClassLoss { get; init; }
    internal bool Minimum { get; init; }
    internal bool OmitZeroPoint { get; init; }
    internal bool PerChannel { get; init; }
    internal RotationCase Rotation { get; init; }
    internal QuantizedCase Product { get; init; }
    internal bool ByteMask { get; init; }
    internal bool SelectionGradient { get; init; }
    internal SegmentMethod SegmentMethod { get; init; }
    internal bool RightShift { get; init; }
    internal int NormOrder { get; init; }
    internal bool MatrixIdentity { get; init; }
    internal LabelPolicy Labels { get; init; }
    internal SampleDistribution Distribution { get; init; }
    internal SampleLaw? WordLaw { get; init; }
    internal int AdjointPort { get; init; }
    internal bool TimeMajor { get; init; }
    internal bool GroupedAdjoint { get; init; }
    internal bool DenseLayer { get; init; }
    internal DoubleFunction? PrecisionMethod { get; init; }
    internal ScalarType RightPrecision { get; init; }
    internal SampleInputs WordSource { get; init; }
    internal bool FixedShape { get; init; }
    internal DataSelection? Selection { get; init; }
    internal int SelectionRank { get; init; }
    internal IndexedOperation? Coordinates { get; init; }

    public static ProbeKind Of(TensorRegion program, RegionStep step)
    {
        if (step.Operation is CombinationRows or FlatSection)
            return new(step.Operation.Kind, ScalarType.Float32) { SequenceProjection = true };
        if (step.Operation is RandomSample sample) return SamplingProbe.Of(sample);
        if (step.Operation is CounterRandom) return new(OperationKind.CounterRandom, ScalarType.Float32);
        if (step.Operation is SobolSequence digital) return SobolProbe.Kind(digital.Step);
        if (step.Operation is SampleTransform transform) return WordProbe.Of(transform);
        if (step.Operation is TemporalConvolution or ProductGradient or ConvolutionGradient)
            return AdjointProductProbe.Of(step.Operation);
        if (step.Operation is DoubleArithmetic realPower)
            return DoubleProbe.Of(realPower, program.Values[step.Inputs[0]].Type,
                step.Inputs.Length == 2 ? program.Values[step.Inputs[1]].Type : ScalarType.Unknown);
        if (step.Operation is IndexedOperation { CoordinateColumns: > 0 } coordinates)
            return new(coordinates.Kind, ScalarType.Float32) { Coordinates = coordinates };
        if (FactoryProbe.Supports(step.Operation.Kind))
        {
            var args = step.Inputs.Select(i => program.Values[i]).ToArray();
            return new(step.Operation.Kind, args[0].Type, RegionShapes.Infer(step.Operation, args).Type)
            { Labels = step.Operation is CategoryIndicator oneHot ? oneHot.Policy : default };
        }
        if (step.Operation is ControlFlow) return new(step.Operation.Kind, ScalarType.Float32);
        if (step.Operation is RecurrentLayer recurrent)
            return new(recurrent.Kind, ScalarType.Float32) { Recurrence = RecurrentProbe.Of(recurrent) };
        if (step.Operation is FiniteDifference derivative)
            return new(derivative.Kind, ScalarType.Float32)
                { EdgeOrder = derivative.EdgeOrder, NonuniformAxis = derivative.Coordinates };
        if (step.Operation is MatrixPower power)
            return new(power.Kind, ScalarType.Float32) { MatrixIdentity = power.Exponent == 0 };
        if (step.Operation is FourierTransform or MatrixRoutine)
            return new(step.Operation.Kind, ScalarType.Float32);
        if (step.Operation is SpectralTransform spectral)
            return new(spectral.Kind, ScalarType.Float32)
                { Spectrum = SpectralProbe.Of(spectral, program.Values[step.Inputs[0]]) };
        if (step.Operation is CacheUpdate cache)
            return new(cache.Kind, ScalarType.Float32) { Cache = new(cache.Positioned, cache.Circular) };
        if (step.Operation is DeformableConvolution deformation)
            return new(deformation.Kind, ScalarType.Float32) { Deformation = DeformableProbe.Of(deformation) };
        if (step.Operation is ActivationGradient { Kind: OperationKind.RReluGradient } randomized)
            return new(randomized.Kind, ScalarType.Float32) { UsesNoise = randomized.UsesNoise };
        if (step.Operation is DataSelection selection)
        {
            var input = program.Values[step.Inputs[0]];
            return new(selection.Kind, input.Type) { Selection = selection, SelectionRank = input.Dimensions.Length };
        }
        if (step.Operation is TopDetection)
            return new(OperationKind.NonMaxSuppression, ScalarType.Float32, ScalarType.Int64);
        if (SpatialNormProbe.Supports(step.Operation.Kind))
            return new(step.Operation.Kind, ScalarType.Float32) { NormOrder = SpatialNormProbe.Order(step.Operation) };
        if (step.Operation is TensorSeries { Kind: OperationKind.MaskScale } maskScale)
            return new(maskScale.Kind, ScalarType.Float32) { ByteMask = maskScale.Variant };
        if (step.Operation is TensorSeries { Kind: OperationKind.MaskedScatter, Variant: true })
            return new(OperationKind.MaskedScatter, ScalarType.Float32) { SelectionGradient = true };
        if (step.Operation is SegmentReduction segment)
            return new(segment.Kind, ScalarType.Float32) { SegmentMethod = segment.Method };
        if (step.Operation is EmbeddingRenorm) return new(OperationKind.EmbeddingRenorm, ScalarType.Float32);
        if (step.Operation is BitTransform bit)
            return new(bit.Kind, program.Values[step.Inputs[0]].Type) { RightShift = bit.ShiftRight };
        if (step.Operation is QuantizedProduct product)
            return new(product.Kind, ScalarType.UInt8)
            {
                Product = new(product.LeftZero, product.RightZero, product.Window?.HasBias == true)
            };
        if (step.Operation is RotaryEmbedding rotation)
            return new(OperationKind.RotaryEmbedding, ScalarType.Float32)
            {
                Rotation = RotationCase.Of(rotation, program.Values[step.Inputs[0]])
            };
        if (step.Operation is DynamicQuantization dynamicQuantization)
            return new(dynamicQuantization.Kind, ScalarType.Float32) { QuantizedOutput = dynamicQuantization.Output };
        if (step.Operation is LinearQuantization quantization)
        {
            var input = program.Values[step.Inputs[0]].Type;
            var zero = quantization.HasZeroPoint ? program.Values[step.Inputs[2]].Type : ScalarType.Unknown;
            return new(quantization.Kind, input, quantization.Resolve(input, zero))
            {
                OmitZeroPoint = !quantization.HasZeroPoint,
                PerChannel = !program.Values[step.Inputs[1]].Dimensions.IsEmpty
            };
        }
        if (step.Operation is PaddingGradient reversePadding)
            return new(reversePadding.Kind, ScalarType.Float32)
                { SpatialRank = reversePadding.SpatialRank, Border = reversePadding.Padding.Mode };
        if (step.Operation is ClassIndexLoss loss)
            return new(loss.Kind, ScalarType.Float32)
            {
                ClassLoss = new(loss.Reduction, loss.Weighted, loss.ReturnWeight, loss.NegativeIgnoredZero)
            };
        if (step.Operation is GridAdjoint reverseGrid)
            return new(reverseGrid.Kind, ScalarType.Float32)
                { Grid = GridProbe.Of((PortableOperation?)reverseGrid.Sampler ?? reverseGrid.Affine!), GridCoordinates = reverseGrid.Coordinates };
        if (step.Operation is GridSampling or AffineGrid)
            return new(step.Operation.Kind, ScalarType.Float32) { Grid = GridProbe.Of(step.Operation) };
        if (step.Operation is RoiPooling roi)
            return new(roi.Kind, ScalarType.Float32) { Roi = RoiProbe.Of(roi) };
        if (step.Operation is ImageColumns patch)
            return new(patch.Kind, ScalarType.Float32) { Patch = PatchProbe.Of(patch) };
        if (step.Operation is SlidingWindow { Reverse: true } sliding)
            return new(OperationKind.WindowGradient, ScalarType.Float32) { Overlap = sliding.Step < sliding.Size };
        if (step.Operation is ExtremumValue extremum)
            return new(OperationKind.Extrema, ScalarType.Float32) { Minimum = extremum.Minimum };
        if (step.Operation is StatisticalReduction { ReturnMean: true })
            return new(step.Operation.Kind, ScalarType.Float32) { ReturnMean = true };
        if (step.Operation is BatchStage phase)
            return new(phase.Kind, ScalarType.Float32) { BatchPhase = phase.Function, NormalizationPort = phase.Projection };
        if (step.Operation is CtcAlignment alignment)
            return new(alignment.Kind, ScalarType.Float32) { Alignment = alignment.Port };
        if (step.Operation is ConvolutionCombination combinedWindow)
            return new(combinedWindow.Kind, ScalarType.Float32)
                { Combination = combinedWindow.SecondOrder ? 2 : combinedWindow.ResidualScale.HasValue ? 1 : 0 };
        if (step.Operation is GradientScale scaleStage)
            return new(scaleStage.Kind, ScalarType.Float32) { ScaleStage = scaleStage.Stage };
        if (step.Operation is OptimizerProjection optimizer)
            return new(optimizer.Kind, ScalarType.Float32)
                { Update = optimizer.Family, TensorRate = optimizer.TensorRate, NormalizationPort = optimizer.Projection };
        if (step.Operation is RecurrentAdjoint layerGradient)
            return new(layerGradient.Kind, ScalarType.Float32) { NormalizationPort = layerGradient.Projection };
        if (step.Operation is RecurrentCellStep cellStep)
            return new(cellStep.Kind, ScalarType.Float32) { CellProjection = cellStep };
        if (step.Operation is AttentionResult training)
            return new(OperationKind.Attention, ScalarType.Float32)
            {
                AttentionProjection = new(new Attention(training.Layer.Causal, masked: training.Layer.Masked),
                    training.Projection, training.Backward, training.Layout)
            };
        if (step.Operation is Attention { ReturnWeights: true })
            return new(OperationKind.Attention, ScalarType.Float32) { ReturnWeights = true };
        if (step.Operation is BatchStatistics batch)
            return new(batch.Kind, ScalarType.Float32)
                { NormalizationPort = batch.Projection, TrainingBatch = true, BatchUpdates = batch.Momentum.HasValue };
        if (step.Operation is Normalization norm)
            return new(norm.Kind, ScalarType.Float32) { NormalizationPort = norm.Projection, UnitScale = !norm.HasScale };
        if (step.Operation is ChannelNormalization { Projection: > 0 } grouped)
            return new(grouped.Kind, ScalarType.Float32) { NormalizationPort = grouped.Projection };
        if (step.Operation is GroupNormAdjoint groupGradient)
            return new(groupGradient.Kind, ScalarType.Float32) { NormalizationPort = groupGradient.Projection };
        if (step.Operation is SampleLoss sampleObjective)
            return new(sampleObjective.Kind, ScalarType.Float32)
                { SampleObjective = new(sampleObjective.Reduction, sampleObjective.LogInput || sampleObjective.LogTarget || sampleObjective.Swap, sampleObjective.Full) };
        if (step.Operation is CumulativeExtremum prefixScan)
            return new(prefixScan.Kind, ScalarType.Float32, prefixScan.Indices ? ScalarType.Int64 : ScalarType.Float32)
                { MinimumPrefix = prefixScan.Minimum };
        if (step.Operation is IndexedPoolAdjoint poolGradient)
            return new(poolGradient.Kind, ScalarType.Float32)
                { AdaptiveWindow = poolGradient.Positions.Windows == null, ReplayPool = step.Inputs.Length == 2 };
        if (step.Operation is FractionalPooling fractions)
            return new(fractions.Kind, ScalarType.Float32, fractions.Indices ? ScalarType.Int64 : ScalarType.Float32)
                { SpatialRank = fractions.SpatialRank };
        if (step.Operation is IndexedPooling picked)
            return new(picked.Kind, ScalarType.Float32, picked.Indices ? ScalarType.Int64 : ScalarType.Float32)
                { AdaptiveWindow = picked.Windows == null };
        if (step.Operation is ActivatedProduct active)
            return new(active.Kind, ScalarType.Float32) { UseGelu = active.UseGelu };
        if (step.Operation is ColumnNorm columns)
            return new(columns.Kind, ScalarType.Float32) { Minimum = columns.Minimum };
        if (step.Operation is PowerBasis basis)
            return new(basis.Kind, ScalarType.Float32) { Invert = !basis.Ascending };
        if (step.Operation is SliceRenorm)
            return new(OperationKind.SliceRenorm, ScalarType.Float32);
        if (step.Operation is DenseContraction contraction)
            return new(contraction.Kind, ScalarType.Float32)
            {
                LeadingAxis = contraction.Kind == OperationKind.CrossProduct &&
                    new ContractionLayout(contraction, step.Inputs.Select(i => program.Values[i]).ToArray()).Axis == 0,
                BilinearBias = contraction.Kind == OperationKind.BilinearProduct && step.Inputs.Length == 4
            };
        if (step.Operation is VectorMetric metric)
            return new(metric.Kind, ScalarType.Float32)
            {
                LeadingAxis = metric.Kind == OperationKind.CosineSimilarity &&
                    (metric.Axis == 0 || metric.Axis == -program.Values[step.Inputs[0]].Dimensions.Length),
                ProductMetric = metric.UseProduct,
                KeepMetricAxis = metric.KeepDimensions,
                OffsetMetric = metric.Kind == OperationKind.PairwiseDistance && metric.Epsilon != 0
            };
        if (step.Operation is WeightScaling scaling)
            return new(scaling.Kind, ScalarType.Float32) { NormalizationPort = scaling.Projection, LastChannel = scaling.Axis != 0 };
        if (step.Operation is SliceUpdate update)
            return new(update.Kind, ScalarType.Float32) { SingleRow = update.Selection.RemoveAxis };
        if (step.Operation is SequenceReversal reverse)
            return new(reverse.Kind, program.Values[step.Inputs[0]].Type) { BatchFirst = reverse.BatchFirst };
        if (step.Operation is SequencePadding sequences)
            return new(sequences.Kind, program.Values[step.Inputs[0]].Type)
                { BatchFirst = sequences.BatchFirst, LeftPadding = sequences.Left };
        if (step.Operation is TransformerEncoder encoder)
            return new(encoder.Kind, ScalarType.Float32) { UseGelu = encoder.UseGelu, NormFirst = encoder.NormFirst };
        if (step.Operation is ProjectedSelfAttention self)
            return new(self.Kind, ScalarType.Float32)
                { ReturnWeights = self.ReturnWeights, AverageHeads = self.ReturnWeights && self.AverageWeights };
        if (step.Operation is PackedAttentionProjection qkv)
            return new(qkv.Kind, ScalarType.Float32) { QkvPort = qkv.Projection };
        if (step.Operation is LayerNormAdjoint normGradient)
            return new(normGradient.Kind, ScalarType.Float32) { NormalizationPort = normGradient.Projection };
        if (step.Operation is EmbeddingBagAdjoint gradientBag)
            return new(OperationKind.EmbeddingBagGradient, ScalarType.Float32)
                { SampleWeights = gradientBag.PerSample, HasBagOffsets = gradientBag.HasOffsets };
        if (step.Operation is EmbeddingBag bag)
            return new(OperationKind.EmbeddingBag, ScalarType.Float32)
                { BagPort = bag.Projection, IncludeLastOffset = bag.IncludeLastOffset };
        if (step.Operation is TensorRepeats runs)
            return new(OperationKind.RepeatInterleave, runs.Indices ? ScalarType.Int64 : ScalarType.Float32)
                { TensorLengths = true };
        if (step.Operation is FloatDecomposition split)
            return new(OperationKind.Frexp, ScalarType.Float32) { ExponentComponent = split.Exponent };
        if (step.Operation is OrderStatistic statistic)
            return new(OperationKind.OrderStatistics, ScalarType.Float32)
                { OrderIndices = statistic.Indices, IgnoreNaN = statistic.IgnoreNaN,
                  Kth = statistic.K != null, FrequencyMode = statistic.Mode };
        if (step.Operation is TensorQuantile quantile)
            return new(OperationKind.Quantile, ScalarType.Float32)
                { IgnoreNaN = quantile.IgnoreNaN, QuantileMethod = quantile.Method };
        if (step.Operation is MaxUnpooling unpool)
            return new(OperationKind.MaxUnpool, ScalarType.Float32)
                { ChannelIndices = !unpool.GlobalIndices, SpatialRank = unpool.SpatialRank };
        if (step.Operation is SortedInsertion lookupBounds)
            return new(OperationKind.SearchSorted, program.Values[step.Inputs[0]].Type) { UpperBound = lookupBounds.Right };
        if (step.Operation is SetMembership membership)
            return new(OperationKind.IsIn, program.Values[step.Inputs[0]].Type) { Invert = membership.Invert };
        if (step.Operation is GatherAdjoint lookup)
            return new(lookup.Kind, ScalarType.Float32) { Lookup = GatherGradientProbe.Mode(lookup) };
        if (step.Operation is AveragePoolAdjoint average)
            return new(OperationKind.AveragePoolGradient, ScalarType.Float32)
            {
                Average = average.Global ? AverageMode.Global :
                    average.ExcludePadding ? AverageMode.Edge : AverageMode.Fixed,
                SpatialRank = average.SpatialRank
            };
        if ((step.Operation as FilteredResize ??
             (step.Operation as ResizeAdjoint)?.Forward as FilteredResize) is { } filter)
            return new(step.Operation.Kind, ScalarType.Float32)
            {
                Sampling = filter.Sampling, SpatialRank = 2,
                ShrinkingFilter = filter.Source[2] > filter.Parameters[0] || filter.Source[3] > filter.Parameters[1]
            };
        if (step.Operation is ResizeAdjoint adjoint)
            return new(OperationKind.ResizeGradient, ScalarType.Float32)
            { Sampling = adjoint.Forward.Sampling, SpatialRank = adjoint.SpatialRank };
        if (step.Operation is LinearResize linear)
            return new(OperationKind.Resize, program.Values[step.Inputs[0]].Type)
            { Sampling = linear.Sampling, SpatialRank = linear.Rank - 2 };
        int data = step.Operation.Kind == OperationKind.Where ? 1 : 0;
        if (step.Operation is TensorBitCast bits)
            return new(OperationKind.BitCast, program.Values[step.Inputs[0]].Type, bits.Target);
        var output = step.Operation is TensorConversion conversion
            ? conversion.Target ?? program.Values[step.Inputs[1]].Type : ScalarType.Unknown;
        return new(step.Operation.Kind, program.Values[step.Inputs[data]].Type, output, step.Operation is CumulativeScan { Wide: true });
    }

    public static IEnumerable<ProbeKind> All()
    {
        foreach (var op in Enum.GetValues<OperationKind>())
        {
            if (op == OperationKind.FiniteDifference)
            {
                for (int order = 1; order <= 2; ++order)
                {
                    yield return new(op, ScalarType.Float32) { EdgeOrder = order };
                    yield return new(op, ScalarType.Float32) { EdgeOrder = order, NonuniformAxis = true };
                }
                continue;
            }
            if (op is OperationKind.LinearSpace or OperationKind.LogSpace)
            {
                yield return new(op, ScalarType.Float32);
                continue;
            }
            if (op == OperationKind.CounterRandom)
            {
                yield return new(op, ScalarType.Float32);
                continue;
            }
            if (op == OperationKind.SobolSequence)
            {
                foreach (var sobol in Enum.GetValues<SobolStep>()) yield return SobolProbe.Kind(sobol);
                continue;
            }
            if (op == OperationKind.RandomSample)
            {
                foreach (var sample in SamplingProbe.Cases()) yield return sample;
                foreach (var word in WordProbe.Cases()) yield return word;
                continue;
            }
            if (op is OperationKind.ProductGradient or OperationKind.ConvolutionGradient)
            {
                foreach (var key in AdjointProductProbe.Cases(op)) yield return key;
                continue;
            }
            if (op is OperationKind.Histogram or OperationKind.BinCount)
            {
                yield return new(op, op == OperationKind.Histogram ? ScalarType.Float32 : ScalarType.Int64);
                continue;
            }
            if (ObjectiveProbe.Supports(op) || MarginObjective.Supports(op) ||
                op is OperationKind.Covariance or OperationKind.Correlation)
            {
                yield return new(op, ScalarType.Float32);
                continue;
            }
            if (op == OperationKind.RReluGradient)
            {
                yield return new(op, ScalarType.Float32) { UsesNoise = true };
                yield return new(op, ScalarType.Float32);
                continue;
            }
            if (TensorSeries.Supports(op))
            {
                yield return new(op, ScalarType.Float32);
                if (op == OperationKind.MaskScale) yield return new(op, ScalarType.Float32) { ByteMask = true };
                if (op == OperationKind.MaskedScatter) yield return new(op, ScalarType.Float32) { SelectionGradient = true };
                continue;
            }
            if (SegmentProbe.Supports(op))
            {
                if (op == OperationKind.EmbeddingRenorm) yield return new(op, ScalarType.Float32);
                else
                    foreach (var method in Enum.GetValues<SegmentMethod>())
                        yield return new(op, ScalarType.Float32) { SegmentMethod = method };
                continue;
            }
            if (SpecialArithmetic.Supports(op))
            {
                yield return new(op, op is OperationKind.Gcd or OperationKind.Lcm ? ScalarType.Int64 : ScalarType.Float32);
                continue;
            }
            if (FactoryProbe.Supports(op))
            {
                foreach (var sample in FactoryProbe.Cases(op)) yield return sample;
                continue;
            }
            if (op is OperationKind.SliceScatter or OperationKind.SliceGradient)
            {
                yield return new(op, ScalarType.Float32);
                yield return new(op, ScalarType.Float32) { SingleRow = true };
                continue;
            }
            if (op == OperationKind.ReverseSequence)
            {
                foreach (var dataType in new[] { ScalarType.Float32, ScalarType.Int64 })
                foreach (bool batchFirst in new[] { false, true })
                    yield return new(op, dataType) { BatchFirst = batchFirst };
                continue;
            }
            if (op == OperationKind.PadSequence)
            {
                foreach (var dataType in new[] { ScalarType.Float32, ScalarType.Int64 })
                foreach (bool batchFirst in new[] { false, true })
                foreach (bool left in new[] { false, true })
                    yield return new(op, dataType) { BatchFirst = batchFirst, LeftPadding = left };
                continue;
            }
            if (op == OperationKind.TransformerEncoderLayer)
            {
                foreach (bool gelu in new[] { false, true })
                foreach (bool normFirst in new[] { false, true })
                    yield return new(op, ScalarType.Float32) { UseGelu = gelu, NormFirst = normFirst };
                continue;
            }
            if (op == OperationKind.SelfAttention)
            {
                yield return new(op, ScalarType.Float32);
                yield return new(op, ScalarType.Float32) { ReturnWeights = true };
                yield return new(op, ScalarType.Float32) { ReturnWeights = true, AverageHeads = true };
                continue;
            }
            if (SampleLoss.Supports(op))
            {
                foreach (var variant in SampleLossProbe.Cases(op))
                    yield return new(op, ScalarType.Float32) { SampleObjective = variant };
                continue;
            }
            if (op == OperationKind.PairwiseDistance)
            {
                foreach (bool offset in new[] { false, true })
                foreach (bool keep in new[] { false, true })
                    yield return new(op, ScalarType.Float32) { OffsetMetric = offset, KeepMetricAxis = keep };
                continue;
            }
            if (op is OperationKind.ColumnNorm or OperationKind.Vandermonde)
            {
                yield return new(op, ScalarType.Float32);
                yield return op == OperationKind.ColumnNorm
                    ? new(op, ScalarType.Float32) { Minimum = true }
                    : new(op, ScalarType.Float32) { Invert = true };
                continue;
            }
            if (op == OperationKind.CumulativeExtrema)
            {
                foreach (var type in new[] { ScalarType.Float32, ScalarType.Int64 })
                    foreach (bool minimum in new[] { true, false })
                        yield return new(op, ScalarType.Float32, type) { MinimumPrefix = minimum };
                continue;
            }
            if (op == OperationKind.IndexedMaxPoolGradient)
            {
                yield return new(op, ScalarType.Float32) { AdaptiveWindow = true };
                yield return new(op, ScalarType.Float32) { ReplayPool = true };
                yield return new(op, ScalarType.Float32);
                continue;
            }
            if (op == OperationKind.FractionalPool)
            {
                foreach (var type in new[] { ScalarType.Float32, ScalarType.Int64 })
                    foreach (int rank in new[] { 2, 3 })
                        yield return new(op, ScalarType.Float32, type) { SpatialRank = rank };
                continue;
            }
            if (op == OperationKind.IndexedMaxPool)
            {
                foreach (var type in new[] { ScalarType.Float32, ScalarType.Int64 })
                    foreach (bool adaptive in new[] { true, false })
                        yield return new(op, ScalarType.Float32, type) { AdaptiveWindow = adaptive };
                continue;
            }
            if (op == OperationKind.ActivatedGemm)
            {
                yield return new(op, ScalarType.Float32);
                yield return new(op, ScalarType.Float32) { UseGelu = true };
                continue;
            }
            if (op == OperationKind.DistanceMatrix)
            {
                yield return new(op, ScalarType.Float32);
                yield return new(op, ScalarType.Float32) { ProductMetric = true };
                continue;
            }
            if (op == OperationKind.BilinearProduct)
            {
                yield return new(op, ScalarType.Float32);
                yield return new(op, ScalarType.Float32) { BilinearBias = true };
                continue;
            }
            if (op is OperationKind.CosineSimilarity or OperationKind.CrossProduct)
            {
                yield return new(op, ScalarType.Float32);
                yield return new(op, ScalarType.Float32) { LeadingAxis = true };
                continue;
            }
            if (op is OperationKind.WeightNormalization or OperationKind.WeightNormalizationGradient)
            {
                foreach (bool last in new[] { false, true })
                for (int port = 0; port <= 1; ++port)
                    yield return new(op, ScalarType.Float32) { NormalizationPort = port, LastChannel = last };
                continue;
            }
            if (op == OperationKind.AttentionProjection)
            {
                for (int port = 0; port <= 2; ++port)
                    yield return new(op, ScalarType.Float32) { QkvPort = port };
                continue;
            }
            if (op is OperationKind.LayerNormalization or OperationKind.RMSNormalization)
            {
                int ports = op == OperationKind.LayerNormalization ? 3 : 2;
                for (int port = 0; port < ports; ++port)
                    yield return new(op, ScalarType.Float32) { NormalizationPort = port, UnitScale = true };
            }
            if (op is OperationKind.BatchNormalization or OperationKind.BatchNormalizationGradient)
            {
                if (op == OperationKind.BatchNormalization) yield return new(op, ScalarType.Float32);
                foreach (var phase in BatchStageProbe.Cases(op)) yield return phase;
                for (int port = 0; port <= 2; ++port)
                    yield return new(op, ScalarType.Float32) { NormalizationPort = port, TrainingBatch = true };
                if (op == OperationKind.BatchNormalization)
                    for (int port = 0; port <= 4; ++port)
                        yield return new(op, ScalarType.Float32)
                            { NormalizationPort = port, TrainingBatch = true, BatchUpdates = true };
                continue;
            }
            if (op is OperationKind.RMSNormalization or OperationKind.RMSNormalizationGradient)
            {
                for (int port = 0; port <= 1; ++port)
                    yield return new(op, ScalarType.Float32) { NormalizationPort = port };
                continue;
            }
            if (op is OperationKind.LayerNormalization or OperationKind.LayerNormalizationGradient or
                OperationKind.GroupNormalization or OperationKind.GroupNormalizationGradient)
            {
                for (int port = 0; port <= 2; ++port)
                    yield return new(op, ScalarType.Float32) { NormalizationPort = port };
                continue;
            }
            if (RecurrentLayer.Supports(op))
            {
                foreach (var recurrence in RecurrentProbe.Cases(op))
                    yield return new(op, ScalarType.Float32) { Recurrence = recurrence };
                continue;
            }
            if (op is OperationKind.CtcLoss or OperationKind.CtcGradient)
            {
                foreach (var port in Enum.GetValues<CtcPort>())
                    if ((port is CtcPort.Gradient or CtcPort.PackedGradient) == (op == OperationKind.CtcGradient))
                        yield return new(op, ScalarType.Float32) { Alignment = port };
                continue;
            }
            if (op == OperationKind.CombinedConvolution)
            {
                for (int combination = 0; combination < 3; ++combination)
                    yield return new(op, ScalarType.Float32) { Combination = combination };
                continue;
            }
            if (op == OperationKind.GradientScale)
            {
                foreach (var scaleStage in Enum.GetValues<GradientScaleStage>())
                    yield return new(op, ScalarType.Float32) { ScaleStage = scaleStage };
                continue;
            }
            if (op == OperationKind.OptimizerStep)
            {
                foreach (var optimizerProjection in OptimizerProbe.Cases()) yield return optimizerProjection;
                continue;
            }
            if (op == OperationKind.RecurrentGradient)
            {
                for (int port = 0; port < RecurrentAdjoint.Ports; ++port)
                    yield return new(op,ScalarType.Float32) { NormalizationPort = port };
                continue;
            }
            if (op is OperationKind.CellUpdate or OperationKind.CellAdjoint)
            {
                foreach (var projection in RecurrentCellProbe.Cases(op))
                    yield return new(op, ScalarType.Float32) { CellProjection = projection };
                continue;
            }
            if (op == OperationKind.Attention)
            {
                foreach (var projection in AttentionResultProbe.Cases())
                    yield return new(op, ScalarType.Float32) { AttentionProjection = projection };
                yield return new(op, ScalarType.Float32);
                yield return new(op, ScalarType.Float32) { ReturnWeights = true };
                continue;
            }
            if (op == OperationKind.MatrixPower)
            {
                yield return new(op, ScalarType.Float32) { MatrixIdentity = true };
                yield return new(op, ScalarType.Float32);
                continue;
            }
            if (SpatialNormProbe.Supports(op))
            {
                foreach (var key in SpatialNormProbe.Cases(op)) yield return key;
                continue;
            }
            if (BitTransform.Supports(op) || op == OperationKind.BitCast)
            {
                foreach (var bit in BitProbe.Cases(op)) yield return bit;
                continue;
            }
            if (QuantizedCase.Supports(op))
            {
                foreach (var product in QuantizedCase.Cases(op))
                    yield return new(op, ScalarType.UInt8) { Product = product };
                continue;
            }
            if (op == OperationKind.RotaryEmbedding)
            {
                foreach (var rotation in RotationCase.Cases())
                    yield return new(op, ScalarType.Float32) { Rotation = rotation };
                continue;
            }
            if (op == OperationKind.DynamicQuantizeLinear)
            {
                foreach (var port in Enum.GetValues<QuantizedPort>())
                    yield return new(op, ScalarType.Float32) { QuantizedOutput = port };
                continue;
            }
            if (op is OperationKind.QuantizeLinear or OperationKind.DequantizeLinear)
            {
                bool encode = op == OperationKind.QuantizeLinear;
                foreach (var storage in new[] { ScalarType.UInt8, ScalarType.Int8 })
                    for (int variant = 0; variant < 4; variant++)
                        yield return new(op, encode ? ScalarType.Float32 : storage, encode ? storage : ScalarType.Float32)
                        {
                            OmitZeroPoint = (variant & 1) != 0,
                            PerChannel = (variant & 2) != 0
                        };
                continue;
            }
            if (op == OperationKind.EmbeddingBagGradient)
            {
                yield return new(op, ScalarType.Float32);
                yield return new(op, ScalarType.Float32) { HasBagOffsets = true };
                yield return new(op, ScalarType.Float32) { HasBagOffsets = true, SampleWeights = true };
                continue;
            }
            if (op == OperationKind.EmbeddingBag)
            {
                for (int port = 0; port < 4; ++port)
                {
                    yield return new(op, ScalarType.Float32) { BagPort = port };
                    yield return new(op, ScalarType.Float32) { BagPort = port, IncludeLastOffset = true };
                }
                continue;
            }
            if (op == OperationKind.Frexp)
            {
                yield return new(op, ScalarType.Float32);
                yield return new(op, ScalarType.Float32) { ExponentComponent = true };
                continue;
            }
            if (op == OperationKind.OrderStatistics)
            {
                foreach (bool indices in new[] { false, true })
                {
                    yield return new(op, ScalarType.Float32) { OrderIndices = indices };
                    yield return new(op, ScalarType.Float32) { OrderIndices = indices, IgnoreNaN = true };
                    yield return new(op, ScalarType.Float32) { OrderIndices = indices, Kth = true };
                    yield return new(op, ScalarType.Float32) { OrderIndices = indices, FrequencyMode = true };
                }
                continue;
            }
            if (op == OperationKind.Quantile)
            {
                foreach (var method in Enum.GetValues<QuantileInterpolation>())
                {
                    yield return new(op, ScalarType.Float32) { QuantileMethod = method };
                    yield return new(op, ScalarType.Float32) { QuantileMethod = method, IgnoreNaN = true };
                }
                continue;
            }
            if (op == OperationKind.MaxUnpool)
            {
                foreach (int spatial in new[] { 2, 3 })
                {
                    yield return new(op, ScalarType.Float32) { SpatialRank = spatial };
                    yield return new(op, ScalarType.Float32) { SpatialRank = spatial, ChannelIndices = true };
                }
                continue;
            }
            if (op == OperationKind.SearchSorted)
            {
                foreach (var elementType in new[] { ScalarType.Float32, ScalarType.Int64 })
                {
                    yield return new(op, elementType);
                    yield return new(op, elementType) { UpperBound = true };
                }
                continue;
            }
            if (op == OperationKind.IsIn)
            {
                foreach (var elementType in new[] { ScalarType.Float32, ScalarType.Int64 })
                {
                    yield return new(op, elementType);
                    yield return new(op, elementType) { Invert = true };
                }
                continue;
            }
            if (op is OperationKind.GatherGradient or OperationKind.GatherElementsGradient)
            {
                foreach (var mode in Enum.GetValues<LookupMode>())
                    if ((mode == LookupMode.Elements) == (op == OperationKind.GatherElementsGradient))
                        yield return new(op, ScalarType.Float32) { Lookup = mode };
                continue;
            }
            if (op == OperationKind.AveragePoolGradient)
            {
                for (int d = 2; d <= 3; ++d)
                    foreach (var mode in Enum.GetValues<AverageMode>())
                        yield return new(op, ScalarType.Float32) { Average = mode, SpatialRank = d };
                continue;
            }
            if (op is OperationKind.Resize or OperationKind.ResizeGradient)
                foreach (var sampling in Enum.GetValues<ResizeSampling>().Where(s => s >= ResizeSampling.BicubicHalfPixel))
                {
                    yield return new(op, ScalarType.Float32) { Sampling = sampling, SpatialRank = 2 };
                    yield return new(op, ScalarType.Float32)
                        { Sampling = sampling, SpatialRank = 2, ShrinkingFilter = true };
                }
            if (op == OperationKind.ResizeGradient)
            {
                for (int d = 1; d <= 3; ++d)
                    foreach (var sampling in Enum.GetValues<ResizeSampling>().Where(s => s < ResizeSampling.BicubicHalfPixel))
                        yield return new(op, ScalarType.Float32) { Sampling = sampling, SpatialRank = d };
                continue;
            }
            if (op == OperationKind.PaddingGradient)
            {
                for (int rank = 1; rank <= 3; ++rank)
                    foreach (var border in new[] { BorderMode.Edge, BorderMode.Reflect })
                        yield return new(op, ScalarType.Float32) { SpatialRank = rank, Border = border };
                continue;
            }
            if (ClassLossProbe.Supports(op))
            {
                foreach (var loss in ClassLossProbe.Cases(op))
                    yield return new(op, ScalarType.Float32) { ClassLoss = loss };
                continue;
            }
            if (op is OperationKind.GatherND or OperationKind.ScatterND)
            {
                yield return new(op, ScalarType.Float32);
                yield return new(op, ScalarType.Float32) { Coordinates = IndexedOperation.Columns(op, 2) };
                if (op == OperationKind.ScatterND)
                    yield return new(op, ScalarType.Float32)
                        { Coordinates = IndexedOperation.Columns(op, 2, ScatterReduction.Add) };
                continue;
            }
            if (SelectionProbe.Supports(op))
            {
                yield return new(op, ScalarType.Float32) { Selection = new(op), SelectionRank = 1 };
                if (op == OperationKind.NonZero)
                    yield return new(op, ScalarType.Float32)
                        { Selection = DataSelection.ForView(op, SelectionView.CoordinateRows), SelectionRank = 2 };
                if (op == OperationKind.NonZero)
                    for (int axis = 0; axis < 2; ++axis)
                        yield return new(op, ScalarType.Bool) { Selection = DataSelection.Column(axis), SelectionRank = 2 };
                if (op == OperationKind.Compress)
                    yield return new(op, ScalarType.Float32)
                        { Selection = DataSelection.ForView(op, SelectionView.MaskGrid), SelectionRank = 2 };
                if (op == OperationKind.Unique)
                    yield return new(op, ScalarType.Float32)
                        { Selection = DataSelection.ForView(op, SelectionView.InverseGrid), SelectionRank = 2 };
                if (op == OperationKind.Unique)
                    foreach (int projection in new[] { 0,2,3 })
                    foreach (int? axis in new int?[] { null,1 })
                        yield return new(op, ScalarType.Float32)
                            { Selection = DataSelection.Runs(axis,projection), SelectionRank = 2 };
                continue;
            }
            if (op == OperationKind.NonMaxSuppression)
            {
                yield return new(op, ScalarType.Float32, ScalarType.Int64);
                continue;
            }
            if (op == OperationKind.DeformConv)
            {
                foreach (var deformation in DeformableProbe.Cases())
                    yield return new(op, ScalarType.Float32) { Deformation = deformation };
                continue;
            }
            if (op == OperationKind.TensorScatter)
            {
                foreach (bool positioned in new[] { true, false })
                    foreach (bool circular in new[] { false, true })
                        yield return new(op, ScalarType.Float32) { Cache = new(positioned, circular) };
                continue;
            }
            if (op is OperationKind.DFT or OperationKind.STFT)
            {
                foreach (var spectrum in SpectralProbe.Cases(op))
                    yield return new(op, ScalarType.Float32) { Spectrum = spectrum };
                continue;
            }
            if (op is OperationKind.MaxRoiPool or OperationKind.RoiAlign)
            {
                foreach (var roi in RoiProbe.Cases(op))
                    yield return new(op, ScalarType.Float32) { Roi = roi };
                continue;
            }
            if (op is OperationKind.GridSampleGradient or OperationKind.AffineGridGradient)
            {
                foreach (var grid in GridAdjointProbe.Cases(op)) yield return grid;
                continue;
            }
            if (op is OperationKind.GridSample or OperationKind.AffineGrid)
            {
                foreach (var grid in GridProbe.Cases(op))
                    yield return new(op, ScalarType.Float32) { Grid = grid };
                continue;
            }
            if (op is OperationKind.Im2Col or OperationKind.Col2Im)
            {
                foreach (var patch in PatchProbe.Cases())
                    yield return new(op, ScalarType.Float32) { Patch = patch };
                continue;
            }
            if (op is OperationKind.Cast or OperationKind.CastLike)
            {
                if (op == OperationKind.Cast) yield return new(op, ScalarType.Int32, ScalarType.Float32);
                ScalarType[] types = [ScalarType.Float32, ScalarType.Int64, ScalarType.Bool];
                foreach (var from in types)
                    foreach (var to in types)
                        yield return new(op, from, to);
                continue;
            }
            if (op is OperationKind.Not or OperationKind.And or OperationKind.Or or OperationKind.Xor)
                yield return new(op, ScalarType.Bool);
            else
            {
                yield return new(op, ScalarType.Float32);
                if (op == OperationKind.WindowGradient) yield return new(op, ScalarType.Float32) { Overlap = true };
                if (op == OperationKind.Extrema) yield return new(op, ScalarType.Float32) { Minimum = true };
                if (op is OperationKind.StandardDeviation or OperationKind.Variance)
                    yield return new(op, ScalarType.Float32) { ReturnMean = true };
                if (op == OperationKind.Resize)
                {
                    for (int d = 1; d <= 3; ++d)
                    {
                        yield return new(op, ScalarType.Float32) { Sampling = ResizeSampling.LinearHalfPixel, SpatialRank = d };
                        yield return new(op, ScalarType.Float32) { Sampling = ResizeSampling.LinearAligned, SpatialRank = d };
                    }
                }
                if (op == OperationKind.Identity) yield return new(op, ScalarType.Int64);
                if (op is OperationKind.CumSum or OperationKind.CumProd)
                {
                    yield return new(op, ScalarType.Int64);
                    yield return new(op, ScalarType.Float32, Wide: true);
                }
                if (op is OperationKind.Trilu or OperationKind.Shape or OperationKind.Size or OperationKind.Tile or OperationKind.RepeatInterleave)
                {
                    yield return new(op, ScalarType.Int64);
                    yield return new(op, ScalarType.Bool);
                }
                if (op is OperationKind.Identity or OperationKind.Transpose or OperationKind.Equal or
                    OperationKind.Concat or OperationKind.Flatten or OperationKind.Where or
                    OperationKind.ReduceAll or OperationKind.ReduceAny)
                    yield return new(op, ScalarType.Bool);
            }
        }
        yield return new(OperationKind.RepeatInterleave, ScalarType.Int64) { TensorLengths = true };
        yield return new(OperationKind.Slice, ScalarType.Float32) { SequenceProjection = true };
        yield return new(OperationKind.Gather, ScalarType.Float32) { SequenceProjection = true };
        yield return new(OperationKind.RepeatInterleave, ScalarType.Float32) { TensorLengths = true };
        foreach (var temporal in AdjointProductProbe.Cases(OperationKind.Conv)) yield return temporal;
        foreach (var conversion in DoubleProbe.Cases()) yield return conversion;
    }
}

/// <summary>Fixed public fixtures. Neither the graph nor the buffers come from a task.</summary>
internal sealed class CalibrationProbe(ProbeKind kind, int side)
{
    public TensorRegion Program { get; } = Build(kind, side);

    private static TensorRegion Build(ProbeKind kind, int side)
    {
        if (kind.SequenceProjection)
        {
            bool flat = kind.Operation == OperationKind.Slice;
            PortableOperation projection = flat ? new FlatSection(1, [2, side]) : new CombinationRows(2, false);
            int width = flat ? checked(2 * side + 2) : Math.Clamp(side, 2, 128);
            return new([new(ScalarType.Float32, [width])], [new(projection, [0])], [1], 1 << 20);
        }
        var (op, type, output, wide) = kind;
        if (op == OperationKind.FiniteDifference)
        {
            TensorSpec image = new(ScalarType.Float32, [8, side]);
            var derivative = new FiniteDifference(0, kind.EdgeOrder, kind.NonuniformAxis ? null : 2);
            return kind.NonuniformAxis
                ? new([image, new(ScalarType.Float32, [8])], [new(derivative, [0, 1])], [2], 1 << 20)
                : new([image], [new(derivative, [0])], [1], 1 << 20);
        }
        if (op is OperationKind.LinearSpace or OperationKind.LogSpace)
            return new([new(ScalarType.Float32, []), new(ScalarType.Float32, [])],
                [new(new SampledAxis(op, side, op == OperationKind.LinearSpace ? 1 : 2), [0, 1])], [2], 1 << 20);
        if (kind.TensorLengths || op == OperationKind.Frexp) return ComponentProbe.Build(kind, side);
        if (op == OperationKind.CounterRandom)
            return new([new(ScalarType.Float32, [1, 1, 1, 4])], [new(new CounterRandom(0, 0), [0])], [1], 1024);
        if (kind.Sobol is SobolStep sobol) return SobolProbe.Build(sobol,side);
        if (kind.WordLaw != null) return WordProbe.Build(kind, side);
        if (kind.TimeMajor || op is OperationKind.ProductGradient or OperationKind.ConvolutionGradient)
            return AdjointProductProbe.Build(kind, side);
        if (kind.PrecisionMethod != null) return DoubleProbe.Build(kind, side);
        if (op == OperationKind.RandomSample) return SamplingProbe.Build(kind, side);
        if (TensorSeries.Supports(op)) return SeriesProbe.Build(op, side, kind.ByteMask, kind.SelectionGradient);
        if (SegmentProbe.Supports(op)) return SegmentProbe.Build(kind, side);
        if (SpecialArithmetic.Supports(op)) return SpecialProbe.Build(op, side);
        if (ObjectiveProbe.Supports(op)) return ObjectiveProbe.Build(op, side);
        if (op is OperationKind.Histogram or OperationKind.BinCount) return HistogramProbe.Build(op, side);
        if (MarginObjective.Supports(op)) return MarginProbe.Build(op, side);
        if (op is OperationKind.Covariance or OperationKind.Correlation)
            return new([new TensorSpec(ScalarType.Float32, [2, side * 3])],
                [new(new CovarianceMatrix(op), [0])], [1], 1 << 20);
        if (ControlFlow.Supports(op)) return ControlProbe.Build(op, side);
        if (MaskedNormalization.Supports(op)) return MaskedSoftmaxProbe.Build(op, side);
        if (FactoryProbe.Supports(op)) return FactoryProbe.Build(kind, side);
        if (op == OperationKind.ReverseSequence) return SequenceReversalProbe.Build(kind, side);
        if (op == OperationKind.PadSequence) return SequencePaddingProbe.Build(kind, side);
        if (op is OperationKind.SliceScatter or OperationKind.SliceGradient) return SliceUpdateProbe.Build(kind, side);
        if (op == OperationKind.TransformerEncoderLayer) return EncoderProbe.Build(kind, side);
        if (kind.BatchPhase != null) return BatchStageProbe.Build(kind, side);
        if (kind.TrainingBatch) return BatchStatisticsProbe.Build(kind, side);
        if (op == OperationKind.GroupNormalizationGradient) return GroupGradientProbe.Build(kind, side);
        if (SampleLoss.Supports(op)) return kind.SampleObjective.Build(op, side);
        if (op == OperationKind.CumulativeExtrema) return PrefixProbe.Build(kind, side);
        if (op == OperationKind.IndexedMaxPoolGradient) return IndexedPoolProbe.Gradient(kind, side);
        if (op == OperationKind.IndexedMaxPool) return IndexedPoolProbe.Build(kind, side);
        if (op == OperationKind.FractionalPool) return FractionalPoolProbe.Build(kind, side);
        if (op == OperationKind.ActivatedGemm) return ActivatedProductProbe.Build(kind, side);
        if (op is OperationKind.ColumnNorm or OperationKind.SliceRenorm or OperationKind.Vandermonde)
            return MatrixNormProbe.Build(kind, side);
        if (DenseContraction.Supports(op)) return ContractionProbe.Build(kind, side);
        if (VectorMetric.Supports(op)) return MetricProbe.Build(kind, side);
        if (op is OperationKind.WeightNormalization or OperationKind.WeightNormalizationGradient)
            return WeightScalingProbe.Build(kind, side);
        if (kind.Alignment is CtcPort ctcPort) return CtcProbe.Build(ctcPort, side);
        if (kind.Operation == OperationKind.CombinedConvolution) return CombinedConvolutionProbe.Build(kind.Combination, side);
        if (kind.ScaleStage is { } ampStage) return GradientScaleProbe.Build(ampStage, side);
        if (kind.Update != null) return OptimizerProbe.Build(kind, side);
        if (op == OperationKind.RecurrentGradient)
            return RecurrentAdjointProbe.Build(kind.NormalizationPort,side);
        if (kind.CellProjection != null) return RecurrentCellProbe.Build(kind.CellProjection, side);
        if (kind.AttentionProjection != null) return AttentionResultProbe.Build(kind.AttentionProjection, side);
        if (op == OperationKind.SelfAttention) return SelfAttentionProbe.Build(kind, side);
        if (op == OperationKind.AttentionProjection) return AttentionProjectionProbe.Build(kind, side);
        if (op is OperationKind.LayerNormalizationGradient or OperationKind.RMSNormalizationGradient)
            return LayerGradientProbe.Build(kind, side);
        if (RecurrentLayer.Supports(op)) return kind.Recurrence.Build(op, side);
        if (op == OperationKind.DynamicQuantizeLinear) return DynamicQuantizationProbe.Build(kind.QuantizedOutput, side);
        if (op == OperationKind.EmbeddingBagGradient) return EmbeddingBagProbe.Gradient(kind, side);
        if (op == OperationKind.EmbeddingBag) return EmbeddingBagProbe.Build(kind, side);
        if (op == OperationKind.OrderStatistics) return OrderStatisticProbe.Build(kind, side);
        if (op == OperationKind.Quantile) return QuantileProbe.Build(kind, side);
        if (op is OperationKind.LinearAlgebra or OperationKind.Fourier) return SquareMatrixProbe.Build(kind, side);
        if (op == OperationKind.MaxUnpool) return UnpoolProbe.Build(kind, side);
        if (op == OperationKind.SearchSorted) return InsertionProbe.Build(kind, side);
        if (op == OperationKind.IsIn) return MembershipProbe.Build(kind, side);
        if (op is OperationKind.GatherGradient or OperationKind.GatherElementsGradient)
            return GatherGradientProbe.Build(kind, side);
        if (op == OperationKind.AveragePoolGradient) return AverageGradientProbe.Build(kind, side);
        if (kind.Sampling >= ResizeSampling.BicubicHalfPixel) return FilteredResizeProbe.Build(kind, side);
        if (op == OperationKind.ResizeGradient) return ResizeGradientProbe.Build(kind, side);
        if (op == OperationKind.PaddingGradient) return PaddingGradientProbe.Build(kind, side);
        if (op is OperationKind.Det or OperationKind.MatrixPower) return SquareMatrixProbe.Build(kind, side);
        if (SpatialNormProbe.Supports(op)) return SpatialNormProbe.Build(kind, side);
        if (ClassLossProbe.Supports(op)) return kind.ClassLoss.Build(op, side);
        if (op is OperationKind.GridSampleGradient or OperationKind.AffineGridGradient)
            return GridAdjointProbe.Build(kind, side);
        if (op is OperationKind.GridSample or OperationKind.AffineGrid) return kind.Grid.Build(op, side);
        if (op is OperationKind.MaxRoiPool or OperationKind.RoiAlign) return kind.Roi.Build(op, side);
        if (op is OperationKind.DFT or OperationKind.STFT) return kind.Spectrum.Build(op, side);
        if (op == OperationKind.TensorScatter) return kind.Cache.Build(side);
        if (op == OperationKind.DeformConv) return kind.Deformation.Build(side);
        if (kind.Selection != null || SelectionProbe.Supports(op)) return SelectionProbe.Build(kind, side);
        if (kind.Coordinates is { } coordinates) return CoordinateProbe.Build(coordinates, side);
        if (op == OperationKind.NonMaxSuppression) return DetectionProbe.Build(side);
        if (op is OperationKind.Im2Col or OperationKind.Col2Im) return kind.Patch.Build(op, side);
        if (BitTransform.Supports(op) || op == OperationKind.BitCast) return BitProbe.Build(kind, side);
        if (QuantizedCase.Supports(op)) return kind.Product.Build(op, side);
        if (op == OperationKind.RotaryEmbedding) return kind.Rotation.Build(side);
        if (op is OperationKind.QuantizeLinear or OperationKind.DequantizeLinear or
            OperationKind.FakeQuantize or OperationKind.FakeQuantizeGradient)
            return QuantizationProbe.Build(kind, side);
        // A probe without an explicit destination tests a genuine conversion.
        if (output == ScalarType.Unknown) output = type == ScalarType.Float32 ? ScalarType.Bool : ScalarType.Float32;
        PortableOperation operation = op switch
        {
            OperationKind.OrthogonalPolynomial => new OrthogonalPolynomial(PolynomialFamily.Legendre),
            OperationKind.Cast => new TensorConversion(output),
            OperationKind.CastLike => new TensorConversion(),
            OperationKind.Extrema => new ExtremumValue(kind.Minimum, 1, false),
            OperationKind.ArgMax or OperationKind.ArgMin => new IndexReduction(op, 1, false, preferNaN: true),
            OperationKind.Hardmax => new AxisOperation(op, 1),
            OperationKind.ReduceAll or OperationKind.ReduceAny or OperationKind.NaNSum or OperationKind.NaNMean =>
                new StatisticalReduction(op, [1], false),
            OperationKind.StandardDeviation or OperationKind.Variance =>
                new StatisticalReduction(op, [1], false, 1, returnMean: kind.ReturnMean),
            OperationKind.TopK => new RankedSelection(1, Math.Min(side, 3)),
            >= OperationKind.ReduceSum and <= OperationKind.ReduceSumSquare => new Reduction(op, [1], false),
            >= OperationKind.Elu and <= OperationKind.Shrink => new ActivationOperation(op),
            OperationKind.SoftmaxGradient or OperationKind.LogSoftmaxGradient => new AxisOperation(op, 1),
            OperationKind.Softmax or OperationKind.LogSoftmax or OperationKind.Flatten => new AxisOperation(op, 1),
            OperationKind.ChunkConcat => new ChunkConcatenation(1, 2),
            OperationKind.MeshGrid => new MeshCoordinate([side, side], 1),
            OperationKind.BlockDiagonal or OperationKind.FlattenDense or OperationKind.CartesianProduct =>
                new SequenceAssembly(op),
            OperationKind.Stack => new AxisOperation(op, -1),
            OperationKind.Roll => new TensorRoll([1, -1], [0, 1]),
            OperationKind.Rot90 => new QuarterTurn(1, 0, 1),
            OperationKind.Concat => new AxisOperation(op, 0),
            OperationKind.Transpose => new Transpose([1, 0]),
            OperationKind.Conv => new Convolution(2, 1, false, [], [], []),
            OperationKind.ConvTranspose => new TransposedConvolution(2, 1, false, [], [], [], []),
            OperationKind.Gemm => new Gemm(false, true, false),
            OperationKind.OuterProduct => new AffineProduct(op),
            >= OperationKind.AddOuterProduct and <= OperationKind.AddBatchSum => new AffineProduct(op, .5f, -.5f),
            OperationKind.AddCMul or OperationKind.AddCDiv => new ScaledAddition(op, -.75f),
            OperationKind.Logit => new LogOdds(.125f),
            >= OperationKind.ThresholdGradient and <= OperationKind.TanhGeluGradient => new ActivationGradient(op),
            OperationKind.SlidingWindow => new SlidingWindow(0, 2, 1),
            OperationKind.WindowGradient => new SlidingWindow(1, 2, kind.Overlap ? 1 : 2, [side, side]),
            OperationKind.Diagonal or OperationKind.DiagonalEmbedding or OperationKind.DiagonalScatter => new MatrixDiagonal(op, 1),
            OperationKind.Trace => new MatrixDiagonal(op),
            OperationKind.TraceGradient => new MatrixDiagonal(op, matrixShape: [side, side]),
            OperationKind.InactiveDropout => new InactiveDropout(.5),
            OperationKind.Glu or OperationKind.GluGradient or OperationKind.GluTangent or
                OperationKind.GluGradientTangent => new GatedLinearUnit(op, 1),
            OperationKind.RReluGradient => new ActivationGradient(op, kind.UsesNoise ? null : .25f),
            OperationKind.Gelu => new Gelu(),
            OperationKind.Swish => new Swish(),
            OperationKind.Clip => new Clip(true, true),
            OperationKind.Threshold => new ValueThreshold(.125f, -.75f),
            OperationKind.ReplaceNonFinite => new NonFiniteReplacement(-.25f, .5f, -.75f),
            >= OperationKind.AbsoluteLoss and <= OperationKind.SmoothL1LossGradient =>
                new RegressionLoss(op, LossReduction.None, op is OperationKind.SmoothL1Loss or
                    OperationKind.HuberLoss or OperationKind.HuberLossGradient or OperationKind.SmoothL1LossGradient ? .25f : 1),
            OperationKind.AveragePool or OperationKind.MaxPool => new Pooling(op, [2, 2], [2, 2], [], []),
            OperationKind.LayerNormalization or OperationKind.RMSNormalization =>
                new Normalization(op, -1, 1e-5f, false, !kind.UnitScale).Project(kind.NormalizationPort),
            OperationKind.BatchNormalization => new Normalization(op, 1, 1e-5f, true),
            OperationKind.InstanceNormalization => new ChannelNormalization(op, null, 1e-5f),
            OperationKind.GroupNormalization => new ChannelNormalization(op, 2, 1e-5f).Project(kind.NormalizationPort),
            OperationKind.Attention => kind.ReturnWeights ? new Attention().Weights() : new Attention(),
            OperationKind.Shape or OperationKind.Size => new TensorExtent(op),
            OperationKind.Reshape => new ShapeTransform(op, [-1]),
            OperationKind.Squeeze or OperationKind.Unsqueeze => new ShapeTransform(op, [0]),
            OperationKind.Expand => new ShapeTransform(op, [side, side]),
            OperationKind.CumSum => new CumulativeSum(1, wide: wide),
                OperationKind.CumProd => new CumulativeProduct(1, wide: wide),
            OperationKind.Trilu => new Triangle(true),
            OperationKind.Einsum => new EinsteinSum("ij,jk->ik"),
            OperationKind.Tile => new TensorTiling([1, 2]),
            OperationKind.RepeatInterleave => new TensorTiling(2, 1),
            OperationKind.Gather or OperationKind.GatherElements => new GatherOperation(op, 1),
            OperationKind.GatherND or OperationKind.ScatterND => new IndexedOperation(op),
            OperationKind.ScatterElements => new IndexedOperation(op, axis: 1),
            OperationKind.Slice => new SliceOperation(2, [-1], [long.MinValue], [-1], [-1]),
            OperationKind.DepthToSpace or OperationKind.SpaceToDepth => new ChannelRearrangement(op, 2, BlockOrder.Crd),
            OperationKind.ChannelShuffle => new ChannelRearrangement(op, 2),
            OperationKind.Pad => new TensorPadding([1, 2, 2, 1], BorderMode.Constant, -.375f),
            OperationKind.Resize when kind.SpatialRank > 0 => new LinearResize(kind.SpatialRank + 2,
                [1L, 1L, .. Enumerable.Repeat(2L, kind.SpatialRank)], false,
                kind.Sampling == ResizeSampling.LinearAligned),
            OperationKind.Resize => new NearestResize(4, [1, 1, 2, 2], false),
            OperationKind.NumericMask => new NumericMask(OperationKind.GreaterOrEqual),
            _ => new TensorOperation(op)
        };
        TensorSpec square = new(type, [side, side]);
        TensorSpec[] inputs = op switch
        {
            OperationKind.MeshGrid => [new(type, [side])],
            OperationKind.CartesianProduct => [new(type, [side]), new(type, [side])],
            OperationKind.Conv or OperationKind.ConvTranspose => [new(type, [1, 1, side, side]), new(type, [1, 1, 3, 3])],
            OperationKind.AveragePool or OperationKind.MaxPool => [new(type, [1, 1, side, side])],
            OperationKind.Clip => [square, new(type, []), new(type, [])],
            OperationKind.WindowGradient => [new(type, [side, kind.Overlap ? side - 1 : side / 2, 2])],
            OperationKind.DiagonalEmbedding => [new(type, [side - 1])],
            OperationKind.DiagonalScatter => [square, new(type, [side - 1])],
            OperationKind.TraceGradient => [new(type, [])],
            OperationKind.Glu => [new(type, [side, 2 * side])],
            OperationKind.GluGradient => [square, new(type, [side, 2 * side])],
            OperationKind.GluTangent => [square, new(type, [side, 2 * side]), new(type, [side, 2 * side])],
            OperationKind.GluGradientTangent =>
                [new(type, [side, 2 * side]), square, new(type, [side, 2 * side]), square, new(type, [side, 2 * side])],
            OperationKind.RReluGradient => [square, square, square],
            OperationKind.TensorClamp => [square, square, square],
            >= OperationKind.SquaredLossGradient and <= OperationKind.SmoothL1LossGradient => [square, square, square],
            OperationKind.OuterProduct => [new(type, [side]), new(type, [side])],
            OperationKind.AddOuterProduct => [new(type, [side]), new(type, [side]), new(type, [side])],
            OperationKind.AddMatrixVector => [square, new(type, [side]), new(type, [side])],
            OperationKind.AddBatchProduct or OperationKind.AddBatchSum =>
                [new(type, [2, side, side]), new(type, [2, side, side]), new(type, [side])],
            OperationKind.Squeeze => [new(type, [1, side, side])],
            OperationKind.CastLike => [square, new(output, [1])],
            OperationKind.Expand => [new(type, [1, side])],
            OperationKind.Tile or OperationKind.RepeatInterleave => [new(type, [side, side / 2])],
            OperationKind.ExpandLike => [square, new(type, [side])],
            OperationKind.DepthToSpace => [new(type, [1, 8, side / 2, side / 2])],
            OperationKind.SpaceToDepth => [new(type, [1, 2, side, side])],
            OperationKind.ChannelShuffle => [new(type, [1, 6, side / 2, side / 2])],
            OperationKind.Resize when kind.SpatialRank == 1 => [new(type, [1, 2, side / 2])],
            OperationKind.Resize when kind.SpatialRank == 3 => [new(type, [1, 2, 2, side / 2, side / 2])],
            OperationKind.Resize => [new(type, [1, 2, side / 2, side / 2])],
            OperationKind.Gather => [square, new(ScalarType.Int64, [side])],
            OperationKind.GatherElements => [square, new(ScalarType.Int64, [side, side])],
            OperationKind.GatherND => [square, new(ScalarType.Int64, [side, 1])],
            OperationKind.ScatterND => [square, new(ScalarType.Int64, [side, 1]), square],
            OperationKind.ScatterElements => [square, new(ScalarType.Int64, [side, side]), square],
            OperationKind.LayerNormalization or OperationKind.RMSNormalization => kind.UnitScale ? [square] : [square, new(type, [side])],
            OperationKind.InstanceNormalization or OperationKind.GroupNormalization =>
                [new(type, [1, 4, side, side / 4]), new(type, [4]), new(type, [4])],
            OperationKind.BatchNormalization => [new(type, [1, side, side]), new(type, [side]),
                new(type, [side]), new(type, [side]), new(type, [side])],
            OperationKind.Attention => [new(type, [1, 1, side, 4]), new(type, [1, 1, side, 4]), new(type, [1, 1, side, 4])],
            OperationKind.GlobalAveragePool or OperationKind.GlobalMaxPool => [new(type, [1, side, side])],
            OperationKind.Where => [new(ScalarType.Bool, [side, side]), square, square],
            OperationKind.AddCMul or OperationKind.AddCDiv or OperationKind.Lerp => [square, square, square],
            _ when operation.Accepts(2) => [square, square],
            _ => [square]
        };
        // Stable logarithms and the scaled norm need up to 15 intermediate FP32 tensors
        // and comparison masks. The device's own free-memory check still includes them.
        bool expandedProbe = type == ScalarType.Float32 && (op switch
        {
            OperationKind.MatMul or OperationKind.Gemm => side is > 128 and <= 384,
            OperationKind.LogAddExp or OperationKind.LogAddExp2 or OperationKind.Hypot or
                OperationKind.FloorDivide => side == 128,
            OperationKind.TanhGeluGradient or OperationKind.TensorClamp or OperationKind.GluGradientTangent => side == 128,
            _ => false
        });
        // The largest polynomial and distribution probes include all unfused temporaries.
        bool polynomial = op is OperationKind.OrthogonalPolynomial or OperationKind.Erfc or
            OperationKind.BesselK0 or OperationKind.BesselK1 or OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1 or
            OperationKind.BesselI0 or OperationKind.BesselI1 or OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1 or
            OperationKind.InverseErf or
            OperationKind.Erfcx or OperationKind.NormalCdf or OperationKind.LogNormalCdf;
        int budget = op == OperationKind.Einsum && side > 128 ? 12 << 20 :
            op == OperationKind.NormalQuantile && side == 128 ? 5 << 20 :
            polynomial && side == 128 ? 4 << 20 :
            expandedProbe ? 2 << 20 : 1 << 20;
        return new(inputs, [new(operation, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], budget);
    }

    private static (byte[][] Inputs, byte[] Expected) DifferenceData(ProbeKind kind, int side, int seed)
    {
        float[] positions = kind.NonuniformAxis ? [0, 1, 3, 4, 5, 9, 13, 14] : [0, 2, 4, 6, 8, 10, 12, 14];
        byte[] image = new byte[8 * side * sizeof(float)], slopes = new byte[image.Length];
        for (int i = 0; i < 8; ++i)
            for (int j = 0; j < side; ++j)
            {
                float x = positions[i], slope = 2 * x;
                if (kind.EdgeOrder == 1 && i is 0 or 7) slope = x + positions[i == 0 ? 1 : 6];
                float offset = (seed + j) % 13;
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(image)[i * side + j] = x * x + offset;
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(slopes)[i * side + j] = slope;
            }
        return (kind.NonuniformAxis ? [image, System.Runtime.InteropServices.MemoryMarshal.AsBytes(positions.AsSpan()).ToArray()]
            : [image], slopes);
    }

    public (byte[][] Inputs, byte[] Expected) Data(int seed)
    {
        if (kind.SequenceProjection)
        {
            var vector = new float[Program.Values[0].Bytes / sizeof(float)];
            for (int i = 0; i < vector.Length; ++i) vector[i] = ((seed + i * 7) % 31 - 15) * .125f;
            var result = new float[Program.Values[^1].Bytes / sizeof(float)];
            if (kind.Operation == OperationKind.Slice) vector.AsSpan(1, result.Length).CopyTo(result);
            else
            {
                int next = 0;
                for (int i = 0; i < vector.Length; ++i)
                for (int j = i + 1; j < vector.Length; ++j)
                {
                    result[next++] = vector[i];
                    result[next++] = vector[j];
                }
            }
            return ([System.Runtime.InteropServices.MemoryMarshal.AsBytes(vector.AsSpan()).ToArray()],
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(result.AsSpan()).ToArray());
        }
        if (kind.Operation == OperationKind.FiniteDifference) return DifferenceData(kind, side, seed);
        if (kind.Operation is OperationKind.LinearSpace or OperationKind.LogSpace)
        {
            bool power = kind.Operation == OperationKind.LogSpace;
            int width = Program.Values[^1].Bytes / 4;
            var requested = new byte[width * sizeof(float)];
            float start = (seed & 1) == 0 ? -1 : 1;
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(requested);
            for (int j = 0; j < width; ++j)
            {
                double sample = width == 1 ? start : start * (1 - 2d * j / (width - 1));
                samples[j] = (float)(power ? Math.Pow(2, sample) : sample);
            }
            return ([BitConverter.GetBytes(start), BitConverter.GetBytes(-start)], requested);
        }
        if (kind.TensorLengths || kind.Operation == OperationKind.Frexp) return ComponentProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.CounterRandom)
        {
            // Random123 Philox4x32, 10 rounds, all-zero counter and key.
            float[] values = [0x6627e8d5u, 0xe169c58du, 0xbc57ac4cu, 0x9b00dbd8u];
            for (int i = 0; i < values.Length; i++) values[i] = (values[i] + .5f) / 4294967296f;
            return ([new byte[16]], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        }
        if (kind.Sobol is SobolStep sobol) return SobolProbe.Data(sobol,side,seed);
        if (kind.WordLaw != null) return WordProbe.Data(Program, seed);
        if (kind.TimeMajor || kind.Operation is OperationKind.ProductGradient or OperationKind.ConvolutionGradient)
            return AdjointProductProbe.Data(Program, seed);
        if (kind.PrecisionMethod != null) return DoubleProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.RandomSample) return SamplingProbe.Data(Program, side, seed);
        if (TensorSeries.Supports(kind.Operation)) return SeriesProbe.Data(Program, seed);
        if (SegmentProbe.Supports(kind.Operation)) return SegmentProbe.Data(Program, seed);
        if (SpecialArithmetic.Supports(kind.Operation)) return SpecialProbe.Data(Program, seed);
        if (ObjectiveProbe.Supports(kind.Operation)) return ObjectiveProbe.Data(Program, seed);
        if (kind.Operation is OperationKind.Histogram or OperationKind.BinCount) return HistogramProbe.Data(Program, seed);
        if (MarginObjective.Supports(kind.Operation)) return MarginProbe.Data(kind.Operation, side, seed);
        if (kind.Operation is OperationKind.Covariance or OperationKind.Correlation)
            return HistogramProbe.Covariance(kind.Operation, side, seed);
        if (ControlFlow.Supports(kind.Operation)) return ControlProbe.Data(kind.Operation, side, seed);
        if (RecurrentLayer.Supports(kind.Operation)) return RecurrentProbe.Data(Program, side, seed);
        if (kind.Operation is OperationKind.GridSampleGradient or OperationKind.AffineGridGradient)
            return GridAdjointProbe.Data(kind, Program, seed);
        if (kind.Operation is OperationKind.GridSample or OperationKind.AffineGrid) return kind.Grid.Data(Program, seed);
        if (kind.Operation is OperationKind.MaxRoiPool or OperationKind.RoiAlign) return RoiProbe.Data(Program, seed);
        if (kind.Operation is OperationKind.DFT or OperationKind.STFT) return SpectralProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.TensorScatter) return CacheProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.DeformConv) return DeformableProbe.Data(Program, seed);
        if (kind.Selection != null || SelectionProbe.Supports(kind.Operation)) return SelectionProbe.Data(Program, seed);
        if (kind.Coordinates is { } coordinates) return CoordinateProbe.Data(coordinates, Program, seed);
        if (kind.Operation == OperationKind.NonMaxSuppression) return DetectionProbe.Data(Program, seed);
        if (kind.Operation is OperationKind.Det or OperationKind.MatrixPower) return SquareMatrixProbe.Data(Program, seed);
        if (SpatialNormProbe.Supports(kind.Operation)) return SpatialNormProbe.Data(Program, seed);
        if (Program.Steps[0].Operation is BitTransform or TensorBitCast) return BitProbe.Data(Program, seed, side);
        if (Program.Steps[0].Operation is DynamicQuantization) return DynamicQuantizationProbe.Data(Program, seed);
        if (Program.Steps[0].Operation is QuantizedProduct) return QuantizedCase.Data(Program, seed, side);
        if (MaskedNormalization.Supports(kind.Operation)) return MaskedSoftmaxProbe.Data(Program, seed);
        if (FactoryProbe.Supports(kind.Operation)) return FactoryProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.ReverseSequence) return SequenceReversalProbe.Data(Program, side, seed);
        if (kind.Operation == OperationKind.PadSequence) return SequencePaddingProbe.Data(Program, side, seed);
        if (kind.Operation is OperationKind.SliceScatter or OperationKind.SliceGradient)
            return SliceUpdateProbe.Data(Program, side, seed);
        if (kind.Operation == OperationKind.TransformerEncoderLayer) return EncoderProbe.Data(Program, seed);
        if (kind.BatchPhase != null) return BatchStageProbe.Data(kind, side, seed);
        if (kind.TrainingBatch) return BatchStatisticsProbe.Data(kind, side, seed);
        if (kind.Operation == OperationKind.GroupNormalizationGradient) return GroupGradientProbe.Data(Program, side, seed);
        if (SampleLoss.Supports(kind.Operation)) return SampleLossProbe.Data(Program, side, seed);
        if (kind.Operation == OperationKind.CumulativeExtrema) return PrefixProbe.Data(Program, side, seed);
        if (kind.Operation == OperationKind.IndexedMaxPoolGradient) return IndexedPoolProbe.GradientData(side, seed, kind.ReplayPool);
        if (kind.Operation == OperationKind.IndexedMaxPool) return IndexedPoolProbe.Data(Program, side, seed);
        if (kind.Operation == OperationKind.FractionalPool) return FractionalPoolProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.ActivatedGemm) return ActivatedProductProbe.Data(Program, side, seed);
        if (kind.Operation is OperationKind.ColumnNorm or OperationKind.SliceRenorm or OperationKind.Vandermonde)
            return MatrixNormProbe.Data(Program, side, seed);
        if (DenseContraction.Supports(kind.Operation)) return ContractionProbe.Data(Program, side, seed);
        if (VectorMetric.Supports(kind.Operation)) return MetricProbe.Data(Program, side, seed);
        if (kind.Operation is OperationKind.WeightNormalization or OperationKind.WeightNormalizationGradient)
            return WeightScalingProbe.Data(Program, side, seed);
        if (kind.Alignment is CtcPort ctcPort) return CtcProbe.Data(ctcPort, side, seed);
        if (kind.Operation == OperationKind.CombinedConvolution) return CombinedConvolutionProbe.Data(kind.Combination, side, seed);
        if (kind.ScaleStage is { } ampStage) return GradientScaleProbe.Data(ampStage, side, seed);
        if (kind.Update != null) return OptimizerProbe.Data(kind, side, seed);
        if (kind.Operation == OperationKind.RecurrentGradient) return RecurrentAdjointProbe.Data(Program,seed);
        if (kind.CellProjection != null) return RecurrentCellProbe.Data(Program, seed);
        if (kind.AttentionProjection != null) return AttentionResultProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.SelfAttention) return SelfAttentionProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.AttentionProjection) return AttentionProjectionProbe.Data(Program, seed);
        if (kind.Operation is OperationKind.LayerNormalizationGradient or OperationKind.RMSNormalizationGradient)
            return LayerGradientProbe.Data(Program, side, seed);
        if (kind.Operation == OperationKind.EmbeddingBagGradient) return EmbeddingBagProbe.Adjoint(kind, side, seed);
        if (kind.Operation == OperationKind.EmbeddingBag) return EmbeddingBagProbe.Data(kind, side, seed);
        if (kind.Operation == OperationKind.OrderStatistics) return OrderStatisticProbe.Data(kind, side, seed);
        if (kind.Operation == OperationKind.Quantile) return QuantileProbe.Data(kind, side, seed);
        if (kind.Operation is OperationKind.LinearAlgebra or OperationKind.Fourier) return SquareMatrixProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.MaxUnpool) return UnpoolProbe.Data(Program, side, seed);
        if (kind.Operation == OperationKind.SearchSorted) return InsertionProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.IsIn) return MembershipProbe.Data(Program, side, seed);
        if (kind.Operation is OperationKind.GatherGradient or OperationKind.GatherElementsGradient)
            return GatherGradientProbe.Data(Program, seed, side);
        if (kind.Operation == OperationKind.AveragePoolGradient) return AverageGradientProbe.Data(Program, seed);
        if (kind.Sampling >= ResizeSampling.BicubicHalfPixel) return FilteredResizeProbe.Data(Program, kind, seed);
        if (kind.Operation == OperationKind.ResizeGradient) return ResizeGradientProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.PaddingGradient) return PaddingGradientProbe.Data(Program, seed);
        if (ClassLossProbe.Supports(kind.Operation)) return ClassLossProbe.Data(Program, seed);
        if (kind.Operation == OperationKind.RotaryEmbedding) return kind.Rotation.Data(Program, seed);
        if (Program.Steps[0].Operation is LinearQuantization or FakeQuantization or QuantizationGradient)
            return QuantizationProbe.Data(Program, seed);
        var op = kind.Operation;
        var inputs = new byte[Program.InputCount][];
        for (int port = 0; port < inputs.Length; port++)
        {
            var spec = Program.Values[port];
            byte[] data = inputs[port] = new byte[spec.Bytes];
            if (spec.Type == ScalarType.Int32)
            {
                var integers = MemoryMarshal.Cast<byte, int>(data);
                for (int i = 0; i < integers.Length; i++) integers[i] = i * 19 + seed - 113;
                continue;
            }
            if (spec.Type == ScalarType.Int64)
            {
                var indices = MemoryMarshal.Cast<byte, long>(data);
                int stride = op is OperationKind.ScatterND or OperationKind.ScatterElements ? 1 : 3;
                for (int i = 0; i < indices.Length; ++i) indices[i] = (i * stride + seed + i / side) % side;
                continue;
            }
            if (spec.Type == ScalarType.Bool)
            {
                for (int i = 0; i < data.Length; i++)
                    data[i] = op is OperationKind.ReduceAll or OperationKind.ReduceAny
                        ? (byte)(((i / side + seed) % 3) switch { 0 => 0, 1 => 1, _ => i % 2 })
                        : (byte)(((i + seed) >> port) & 1);
                continue;
            }
            Span<float> values = MemoryMarshal.Cast<byte, float>(data);
            for (int i = 0; i < values.Length; i++)
            {
                float x = ((i * (port + 3) + seed * (5 + port) + port) % 23 - 11) / 16f;
                values[i] = op switch
                {
                    OperationKind.SoftmaxGradient when port == 1 => 1f / side,
                    OperationKind.LogSoftmaxGradient when port == 1 => -MathF.Log(side),
                    OperationKind.Cast or OperationKind.CastLike => 5 * x,
                    OperationKind.IsNaN when i % 3 == seed % 3 => float.NaN,
                    OperationKind.OrthogonalPolynomial when port == 1 => (i + seed) % (OrthogonalPolynomial.MaximumDegree + 1),
                    OperationKind.NaNSum or OperationKind.NaNMean when i % 3 == seed % 3 => float.NaN,
                    OperationKind.ReduceAll or OperationKind.ReduceAny => ((i / side + seed) % 3) switch
                    {
                        0 => 0f, 1 => i % 2 == 0 ? float.NaN : -1f, _ => i % 2
                    },
                    OperationKind.IsInf when i % 3 == seed % 3 => float.PositiveInfinity,
                    OperationKind.IsFinite when i % 4 == 0 => float.NaN,
                    OperationKind.IsFinite when i % 4 == 1 => float.PositiveInfinity,
                    OperationKind.IsFinite when i % 4 == 2 => float.NegativeInfinity,
                    OperationKind.ReplaceNonFinite when i % 4 == 0 => float.NaN,
                    OperationKind.ReplaceNonFinite when i % 4 == 1 => float.PositiveInfinity,
                    OperationKind.ReplaceNonFinite when i % 4 == 2 => float.NegativeInfinity,
                    OperationKind.MatMul or OperationKind.Einsum when port == 1 => i / side == (i % side + 1) % side ? 1.5f : 0,
                    OperationKind.AddBatchProduct or OperationKind.AddBatchSum when port == 1 =>
                        i / side % side == (i % side + 1) % side ? 1.5f : 0,
                    OperationKind.AddMatrixVector when port == 1 => i == seed % side ? 1.5f : 0,
                    OperationKind.Gemm when port == 1 => i % side == (i / side + 1) % side ? 1.5f : 0,
                    OperationKind.Clip when port == 1 => -.25f,
                    OperationKind.Clip when port == 2 => .375f,
                    OperationKind.BatchNormalization when port == 4 => 1 + x,
                    OperationKind.BesselK0 or OperationKind.BesselK1 or
                        OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1 => 1 + x,
                    OperationKind.InverseErf => GaussianSample(x),
                    OperationKind.NormalQuantile => .5f * (1 + GaussianSample(x)),
                    OperationKind.Entropy => 1 + x,
                    OperationKind.Acosh => 2 + x,
                    OperationKind.Logit => .5f + x,
                    OperationKind.XLogY when port == 1 => 1 + x,
                    OperationKind.Pow or OperationKind.Log or OperationKind.Sqrt or OperationKind.ReduceLogSum or
                        OperationKind.Rsqrt or OperationKind.Log2 or OperationKind.Log10 => 1 + x,
                    OperationKind.ReduceProd => 1 + x / 16,
                    OperationKind.Remainder or OperationKind.FloorDivide or OperationKind.TruncateDivide
                        when i % 31 == 0 => port == 0 ? 1f : .1f,
                    OperationKind.Div or OperationKind.Mod or OperationKind.Reciprocal or OperationKind.AddCDiv or
                        OperationKind.Remainder or OperationKind.FloorDivide or OperationKind.TruncateDivide
                        when x == 0 => 0.25f,
                    OperationKind.ThresholdedRelu or OperationKind.Round or OperationKind.Frac or OperationKind.Trunc => 3 * x,
                    _ => x
                };
            }
        }

        var output = Program.Values[^1];
        byte[] expected = new byte[output.Bytes];
        if (Program.Steps[0].Operation is ImageColumns patches)
        {
            PatchProbe.Reference(new ColumnLayout(patches, Program.Values[0]), patches,
                MemoryMarshal.Cast<byte, float>(inputs[0]), MemoryMarshal.Cast<byte, float>(expected));
            return (inputs, expected);
        }
        if (Program.Steps[0].Operation is SlidingWindow sliding)
        {
            var x = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var result = MemoryMarshal.Cast<byte, float>(expected);
            int count = 1 + (side - 2) / sliding.Step;
            for (int channel = 0; channel < side; ++channel)
            for (int slot = 0; slot < count; ++slot)
            for (int j = 0; j < 2; ++j)
            {
                if (sliding.Reverse)
                    result[channel * side + slot * sliding.Step + j] += x[(channel * count + slot) * 2 + j];
                else result[(slot * side + channel) * 2 + j] = x[(slot + j) * side + channel];
            }
            return (inputs, expected);
        }
        if (Program.Steps[0].Operation is MatrixDiagonal)
        {
            var x = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var y = MemoryMarshal.Cast<byte, float>(inputs[^1]);
            var result = MemoryMarshal.Cast<byte, float>(expected);
            if (op == OperationKind.DiagonalScatter) x.CopyTo(result);
            if (op is OperationKind.TraceGradient or OperationKind.Trace)
            {
                double sum = 0;
                for (int i = 0; i < side; ++i)
                {
                    if (op == OperationKind.TraceGradient) result[i * side + i] = x[0];
                    else sum += x[i * side + i];
                }
                if (op == OperationKind.Trace) result[0] = (float)sum;
            }
            else for (int i = 0; i < side - 1; ++i)
            {
                int address = i * side + i + 1;
                if (op == OperationKind.Diagonal) result[i] = x[address];
                else result[address] = y[i];
            }
            return (inputs, expected);
        }
        if (Program.Steps[0].Operation is ActivationGradient { Kind: OperationKind.RReluGradient } rectifier)
        {
            var seedValues = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var values = MemoryMarshal.Cast<byte, float>(inputs[1]);
            var draws = MemoryMarshal.Cast<byte, float>(inputs[2]);
            var derivative = MemoryMarshal.Cast<byte, float>(expected);
            for (int i = 0; i < derivative.Length; ++i)
                derivative[i] = seedValues[i] * (rectifier.UsesNoise ? draws[i] : values[i] > 0 ? 1f : rectifier.Alpha);
            return (inputs, expected);
        }
        if (Program.Steps[0].Operation is GatedLinearUnit gate)
        {
            var sample = MemoryMarshal.Cast<byte, float>(inputs[gate.SampleIndex]);
            var auxiliary = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var direction = MemoryMarshal.Cast<byte, float>(inputs[^1]);
            var result = MemoryMarshal.Cast<byte, float>(expected);
            for (int i = 0; i < side * side; ++i)
            {
                int left = i + i / side * side, right = left + side;
                double weight = Sigmoid(sample[right]);
                if (op == OperationKind.GluGradientTangent)
                {
                    var seedTangent = MemoryMarshal.Cast<byte, float>(inputs[3]);
                    double first = seedTangent[i] * weight + auxiliary[left] * (1 - weight) * direction[right];
                    result[left] = (float)first;
                    result[right] = (float)((1 - weight) * (first * sample[left] +
                        auxiliary[left] * (direction[left] - sample[left] * weight * direction[right])));
                }
                else if (op == OperationKind.GluGradient)
                {
                    result[left] = (float)(auxiliary[i] * weight);
                    result[right] = (float)(auxiliary[i] * weight * (1 - weight) * sample[left]);
                }
                else result[i] = (float)(op == OperationKind.Glu ? sample[left] * weight :
                    direction[left] * weight + auxiliary[i] * direction[right] * (1 - weight));
            }
            return (inputs, expected);
        }
        if (Program.Steps[0].Operation is RegressionLoss objective)
        {
            var predictions = MemoryMarshal.Cast<byte, float>(inputs[^2]);
            var targets = MemoryMarshal.Cast<byte, float>(inputs[^1]);
            var derivatives = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var result = MemoryMarshal.Cast<byte, float>(expected);
            for (int i = 0; i < result.Length; ++i)
            {
                float d = predictions[i] - targets[i], a = Math.Abs(d);
                float edge = objective.Transition;
                float huber = a < edge ? .5f * d * d : edge * (a - .5f * edge);
                result[i] = op switch
                {
                    OperationKind.AbsoluteLoss => a,
                    OperationKind.SquaredLoss => d * d,
                    OperationKind.HuberLoss => huber,
                    OperationKind.SmoothL1Loss => huber / edge,
                    OperationKind.SquaredLossGradient => 2 * d * derivatives[i],
                    OperationKind.HuberLossGradient => Math.Clamp(d, -edge, edge) * derivatives[i],
                    _ => Math.Clamp(d / edge, -1, 1) * derivatives[i]
                };
            }
            return (inputs, expected);
        }
        if (op == OperationKind.TensorClamp)
        {
            var data = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var low = MemoryMarshal.Cast<byte, float>(inputs[1]);
            var high = MemoryMarshal.Cast<byte, float>(inputs[2]);
            var result = MemoryMarshal.Cast<byte, float>(expected);
            for (int i = 0; i < result.Length; ++i) result[i] = Math.Min(Math.Max(data[i], low[i]), high[i]);
            return (inputs, expected);
        }
        if (Program.Steps[0].Operation is AffineProduct product)
        {
            var x = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var y = MemoryMarshal.Cast<byte, float>(inputs[1]);
            var bias = product.HasAddend ? MemoryMarshal.Cast<byte, float>(inputs[2]) : default;
            var result = MemoryMarshal.Cast<byte, float>(expected);
            int matrix = side * side;
            for (int i = 0; i < result.Length; ++i)
            {
                int column = i % side;
                int k = i / side * side + (column + 1) % side;
                float value = op switch
                {
                    OperationKind.AddMatrixVector => 1.5f * x[i * side + seed % side],
                    OperationKind.AddBatchProduct => 1.5f * x[k],
                    OperationKind.AddBatchSum => 1.5f * (x[k] + x[matrix + k]),
                    _ => x[i / side] * y[column]
                };
                result[i] = product.HasAddend ? .5f * (value - bias[column]) : value;
            }
            return (inputs, expected);
        }
        if (op == OperationKind.OrthogonalPolynomial)
        {
            var source = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var degrees = MemoryMarshal.Cast<byte, float>(inputs[1]);
            var target = MemoryMarshal.Cast<byte, float>(expected);
            for (int i = 0; i < source.Length; i++)
            {
                double x = source[i], square = x * x;
                target[i] = (float)((int)degrees[i] switch
                {
                    0 => 1,
                    1 => x,
                    2 => (3 * square - 1) / 2,
                    3 => x * (5 * square - 3) / 2,
                    4 => ((35 * square - 30) * square + 3) / 8,
                    5 => x * ((63 * square - 70) * square + 15) / 8,
                    6 => (((231 * square - 315) * square + 105) * square - 5) / 16,
                    7 => x * (((429 * square - 693) * square + 315) * square - 35) / 16,
                    8 => ((((6435 * square - 12012) * square + 6930) * square - 1260) * square + 35) / 128,
                    _ => throw new InvalidDataException("Unexpected polynomial calibration degree.")
                });
            }
            return (inputs, expected);
        }
        if (Program.Steps[0].Operation is StatisticalReduction stats)
        {
            for (int row = 0; row < side; row++)
            {
                int count = 0, nonzero = 0;
                double mean = 0, squares = 0, sum = 0;
                for (int col = 0; col < side; col++)
                {
                    int at = row * side + col;
                    double value = kind.Type == ScalarType.Bool ? inputs[0][at] : MemoryMarshal.Cast<byte, float>(inputs[0])[at];
                    if (value != 0) nonzero++;
                    if (double.IsNaN(value)) continue;
                    sum += value;
                    double delta = value - mean;
                    mean += delta / ++count;
                    squares += delta * (value - mean);
                }
                if (stats.Logical)
                {
                    bool truth = op == OperationKind.ReduceAll ? nonzero == side : nonzero != 0;
                    expected[row] = truth ? (byte)1 : (byte)0;
                }
                else
                    MemoryMarshal.Cast<byte, float>(expected)[row] = (float)(op switch
                    {
                        OperationKind.NaNSum => sum,
                        OperationKind.NaNMean => sum / count,
                        _ when stats.ReturnMean => mean,
                        OperationKind.Variance => squares / (count - 1),
                        _ => Math.Sqrt(squares / (count - 1))
                    });
            }
            return (inputs, expected);
        }
        if (op == OperationKind.Trilu)
        {
            int width = output.Bytes / (side * side);
            for (int row = 0; row < side; row++)
            {
                int start = (row * side + row) * width;
                inputs[0].AsSpan(start, (side - row) * width).CopyTo(expected.AsSpan(start));
            }
            return (inputs, expected);
        }
        if (op is OperationKind.CumSum or OperationKind.CumProd)
        {
            for (int row = 0; row < side; row++)
            {
                bool multiply = op == OperationKind.CumProd;
                long integer = multiply ? 1 : 0;
                double sum = integer;
                for (int column = 0; column < side; column++)
                {
                    int i = row * side + column;
                    if (kind.Type == ScalarType.Int64)
                    {
                        var integers = MemoryMarshal.Cast<byte, long>(inputs[0]);
                        if (multiply) integers[i] = column % 7 == 0 ? -1 : 1;
                        integer = multiply ? integer * integers[i] : integer + integers[i];
                        MemoryMarshal.Cast<byte, long>(expected)[i] = integer;
                    }
                    else
                    {
                        var values = MemoryMarshal.Cast<byte, float>(inputs[0]);
                        if (multiply) values[i] = ((column + seed) % 4) switch
                        {
                            0 => -.5f, 1 => 2, 2 => 1.125f, _ => 1
                        };
                        sum = multiply ? sum * values[i] : sum + values[i];
                        if (!kind.Wide) sum = (float)sum;
                        MemoryMarshal.Cast<byte, float>(expected)[i] = (float)sum;
                    }
                }
            }
            return (inputs, expected);
        }
        if (op is OperationKind.Tile or OperationKind.RepeatInterleave)
        {
            int width = output.Bytes / (side * side);
            for (int i = 0; i < side * side; i++)
            {
                int source = op == OperationKind.Tile
                    ? i / side * (side / 2) + i % (side / 2) : i / 2;
                inputs[0].AsSpan(source * width, width).CopyTo(expected.AsSpan(i * width));
            }
            return (inputs, expected);
        }
        if (op is OperationKind.Cast or OperationKind.CastLike)
        {
            for (int i = 0; i < side * side; i++)
            {
                double value = kind.Type switch
                {
                    ScalarType.Int32 => MemoryMarshal.Cast<byte, int>(inputs[0])[i],
                    ScalarType.Int64 => MemoryMarshal.Cast<byte, long>(inputs[0])[i],
                    ScalarType.Bool => inputs[0][i],
                    _ => MemoryMarshal.Cast<byte, float>(inputs[0])[i]
                };
                if (output.Type == ScalarType.Bool) expected[i] = value == 0 ? (byte)0 : (byte)1;
                else if (output.Type == ScalarType.Int64) MemoryMarshal.Cast<byte, long>(expected)[i] = (long)value;
                else MemoryMarshal.Cast<byte, float>(expected)[i] = (float)value;
            }
            return (inputs, expected);
        }
        if (op == OperationKind.Identity && output.Type == ScalarType.Int64)
            return (inputs, inputs[0].ToArray());
        if (op == OperationKind.TopK)
        {
            var data = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var target = MemoryMarshal.Cast<byte, float>(expected);
            var row = new float[side];
            int count = Math.Min(3, side);
            for (int i = 0; i < side; i++)
            {
                data.Slice(i * side, side).CopyTo(row);
                Array.Sort(row);
                for (int k = 0; k < count; k++) target[i * count + k] = row[side - k - 1];
            }
            return (inputs, expected);
        }
        if (op is OperationKind.ArgMin or OperationKind.ArgMax or OperationKind.Hardmax or OperationKind.Extrema)
        {
            var data = MemoryMarshal.Cast<byte, float>(inputs[0]);
            for (int row = 0; row < side; row++)
            {
                var values = data.Slice(row * side, side);
                int best = 0;
                for (int j = 1; j < values.Length; j++)
                    if (op == OperationKind.ArgMin || kind.Minimum ? values[j] < values[best] : values[j] > values[best]) best = j;
                if (op == OperationKind.Hardmax) MemoryMarshal.Cast<byte, float>(expected)[row * side + best] = 1;
                else if (op == OperationKind.Extrema) MemoryMarshal.Cast<byte, float>(expected)[row] = values[best];
                else MemoryMarshal.Cast<byte, long>(expected)[row] = best;
            }
            return (inputs, expected);
        }
        if (op is OperationKind.GatherND or OperationKind.ScatterND or OperationKind.ScatterElements)
        {
            var indices = MemoryMarshal.Cast<byte, long>(inputs[1]);
            var target = MemoryMarshal.Cast<byte, float>(expected);
            var source = MemoryMarshal.Cast<byte, float>(inputs[op == OperationKind.GatherND ? 0 : 2]);
            for (int i = 0; i < target.Length; i++)
            {
                int row = i / side;
                int index = op == OperationKind.ScatterElements
                    ? row * side + (int)indices[i] : (int)indices[row] * side + i % side;
                if (op == OperationKind.GatherND) target[i] = source[index];
                else target[index] = source[i];
            }
            return (inputs, expected);
        }
        if (op == OperationKind.NumericMask)
        {
            var left = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var right = MemoryMarshal.Cast<byte, float>(inputs[1]);
            var target = MemoryMarshal.Cast<byte, float>(expected);
            if (left.Length >= 3)
            {
                left[0] = float.NaN;
                left[1] = float.PositiveInfinity;
                left[2] = right[2];
            }
            for (int i = 0; i < target.Length; i++) target[i] = left[i] >= right[i] ? 1f : 0f;
            return (inputs, expected);
        }
        if (op == OperationKind.Resize)
        {
            var source = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var target = MemoryMarshal.Cast<byte, float>(expected);
            if (kind.SpatialRank > 0)
            {
                Interpolate(source, target, Program.Values[0].Dimensions.AsSpan(), kind.Sampling);
                return (inputs, expected);
            }
            for (int i = 0; i < target.Length; i++)
                target[i] = source[i / side / 2 * (side / 2) + i % side / 2];
            return (inputs, expected);
        }
        if (op == OperationKind.Pad)
        {
            var source = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var target = MemoryMarshal.Cast<byte, float>(expected);
            target.Fill(-.375f);
            for (int row = 0; row < side; ++row)
                source.Slice(row * side, side).CopyTo(target[((row + 1) * (side + 3) + 2)..]);
            return (inputs, expected);
        }
        if (op is OperationKind.DepthToSpace or OperationKind.SpaceToDepth or OperationKind.ChannelShuffle)
        {
            var source = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var target = MemoryMarshal.Cast<byte, float>(expected);
            int width = side / 2, plane = width * width;
            if (op == OperationKind.ChannelShuffle)
            {
                for (int c = 0; c < 6; c++)
                    source.Slice((c % 2 * 3 + c / 2) * plane, plane).CopyTo(target[(c * plane)..]);
            }
            else
            {
                for (int k = 0; k < target.Length; k++)
                {
                    int c = k / (side * side), h = k / side % side, w = k % side;
                    int index = (c * 4 + h % 2 * 2 + w % 2) * plane + h / 2 * width + w / 2;
                    if (op == OperationKind.DepthToSpace) target[k] = source[index];
                    else target[index] = source[k];
                }
            }
            return (inputs, expected);
        }
        if (op is OperationKind.Shape or OperationKind.Size)
        {
            var extents = MemoryMarshal.Cast<byte, long>(expected);
            if (op == OperationKind.Size) extents[0] = (long)side * side;
            else { extents[0] = side; extents[1] = side; }
            return (inputs, expected);
        }
        if (op == OperationKind.ExpandLike)
        {
            for (int i = 0; i < side; ++i) inputs[1].CopyTo(expected, i * inputs[1].Length);
            return (inputs, expected);
        }
        if (op == OperationKind.Slice)
        {
            var x = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var target = MemoryMarshal.Cast<byte, float>(expected);
            for (int i = 0; i < target.Length; ++i)
                target[i] = x[(i / side + 1) * side - 1 - i % side];
            return (inputs, expected);
        }
        if (op is OperationKind.AddCMul or OperationKind.AddCDiv or OperationKind.Lerp)
        {
            var a = MemoryMarshal.Cast<byte, float>(inputs[0]);
            var b = MemoryMarshal.Cast<byte, float>(inputs[1]);
            var c = MemoryMarshal.Cast<byte, float>(inputs[2]);
            var values = MemoryMarshal.Cast<byte, float>(expected);
            for (int i = 0; i < values.Length; ++i)
                values[i] = op switch
                {
                    OperationKind.AddCMul => a[i] - .75f * b[i] * c[i],
                    OperationKind.AddCDiv => a[i] - .75f * b[i] / c[i],
                    _ => (1 - c[i]) * a[i] + c[i] * b[i]
                };
            return (inputs, expected);
        }
        if (op is >= OperationKind.LayerNormalization and <= OperationKind.GatherElements or
            OperationKind.GroupNormalization or OperationKind.InstanceNormalization)
        {
            TransformerReference(op, inputs, MemoryMarshal.Cast<byte, float>(expected));
            return (inputs, expected);
        }
        if (kind.Type == ScalarType.Bool)
            for (int i = 0; i < expected.Length; i++)
                expected[i] = Bool(op, inputs, i);
        else
        {
            ReadOnlySpan<float> x = MemoryMarshal.Cast<byte, float>(inputs[^1]);
            ReadOnlySpan<float> y = [];
            if (inputs.Length > 1)
            {
                y = x;
                x = MemoryMarshal.Cast<byte, float>(inputs[^2]);
            }
            if (op == OperationKind.Clip) x = MemoryMarshal.Cast<byte, float>(inputs[0]);
            if (output.Type == ScalarType.Bool)
                for (int i = 0; i < expected.Length; i++)
                    expected[i] = Compare(op, x[i], y.IsEmpty ? 0 : y[i]) ? (byte)1 : (byte)0;
            else
                Reference(op, inputs[0], x, y, MemoryMarshal.Cast<byte, float>(expected));
        }
        return (inputs, expected);
    }

    private void TransformerReference(OperationKind op, byte[][] inputs, Span<float> output)
    {
        ReadOnlySpan<float> Data(int slot) => MemoryMarshal.Cast<byte, float>(inputs[slot]);
        var x = Data(0);
        if (op is OperationKind.Reshape or OperationKind.Squeeze or OperationKind.Unsqueeze)
        {
            x.CopyTo(output);
            return;
        }
        if (op == OperationKind.Expand)
        {
            for (int i = 0; i < output.Length; ++i) output[i] = x[i % side];
            return;
        }
        if (op is OperationKind.Gather or OperationKind.GatherElements)
        {
            var indices = MemoryMarshal.Cast<byte, long>(inputs[1]);
            for (int i = 0; i < output.Length; i++)
                output[i] = x[i / side * side + (int)indices[i % indices.Length]];
            return;
        }
        var scale = kind.UnitScale ? ReadOnlySpan<float>.Empty : Data(1);
        if (op is OperationKind.GroupNormalization or OperationKind.InstanceNormalization)
        {
            var bias = Data(2);
            int spatial = x.Length / 4;
            int width = op == OperationKind.InstanceNormalization ? spatial : spatial * 2;
            for (int first = 0; first < x.Length; first += width)
            {
                var data = x.Slice(first, width);
                double mean = Reduce(OperationKind.ReduceMean, data), sum = 0;
                foreach (float value in data) sum += (value - mean) * (value - mean);
                double inv = 1 / Math.Sqrt(sum / width + 1e-5);
                if (kind.NormalizationPort > 0)
                {
                    output[first / width] = (float)(kind.NormalizationPort == 1 ? mean : inv);
                    continue;
                }
                for (int i = first; i < first + width; i++)
                    output[i] = (float)((x[i] - mean) * inv * scale[i / spatial] + bias[i / spatial]);
            }
            return;
        }
        if (op == OperationKind.Attention)
        {
            var v = Data(2);
            Span<double> scores = stackalloc double[side];
            for (int row = 0; row < side; ++row)
            {
                double total = 0;
                for (int k = 0; k < side; ++k)
                {
                    double product = 0;
                    for (int d = 0; d < 4; ++d) product += x[row * 4 + d] * scale[k * 4 + d];
                    total += scores[k] = Math.Exp(product / 2);
                }
                if (kind.ReturnWeights)
                {
                    for (int k = 0; k < side; ++k)
                        output[row * side + k] = (float)(scores[k] / total);
                    continue;
                }
                for (int d = 0; d < 4; ++d)
                {
                    double sum = 0;
                    for (int k = 0; k < side; ++k) sum += scores[k] * v[k * 4 + d];
                    output[row * 4 + d] = (float)(sum / total);
                }
            }
            return;
        }
        if (op == OperationKind.BatchNormalization)
        {
            var bias = Data(2);
            var mean = Data(3);
            var variance = Data(4);
            for (int i = 0; i < x.Length; ++i)
            {
                int channel = i / side;
                output[i] = (x[i] - mean[channel]) * scale[channel] / MathF.Sqrt(variance[channel] + 1e-5f) + bias[channel];
            }
            return;
        }
        for (int row = 0; row < side; ++row)
        {
            var data = x.Slice(row * side, side);
            double mean = op == OperationKind.LayerNormalization ? Reduce(OperationKind.ReduceMean, data) : 0;
            double sum = 0;
            foreach (float value in data) sum += (value - mean) * (value - mean);
            double factor = 1 / Math.Sqrt(sum / side + 1e-5);
            if (kind.NormalizationPort > 0)
            {
                output[row] = (float)(op == OperationKind.LayerNormalization && kind.NormalizationPort == 1 ? mean : factor);
                continue;
            }
            for (int j = 0; j < side; ++j)
                output[row * side + j] = (float)((data[j] - mean) * factor * (kind.UnitScale ? 1f : scale[j]));
        }
    }

    private byte Bool(OperationKind op, byte[][] data, int i) => op switch
    {
        OperationKind.Not => (byte)(data[0][i] ^ 1),
        OperationKind.Equal => (byte)(data[0][i] ^ data[1][i] ^ 1),
        OperationKind.And => (byte)(data[0][i] & data[1][i]),
        OperationKind.Or => (byte)(data[0][i] | data[1][i]),
        OperationKind.Xor => (byte)(data[0][i] ^ data[1][i]),
        OperationKind.Transpose => data[0][i % side * side + i / side],
        OperationKind.Concat => data[i / data[0].Length][i % data[0].Length],
        OperationKind.Where => data[data[0][i] == 1 ? 1 : 2][i],
        OperationKind.Identity or OperationKind.Flatten => data[0][i],
        _ => throw new NotSupportedException()
    };

    // Independent tensor-product reference. Each absent spatial axis is a
    // singleton. Distinct probes exercise the rank and the coordinate transform.
    private static void Interpolate(ReadOnlySpan<float> input, Span<float> output, ReadOnlySpan<long> shape,
        ResizeSampling sampling)
    {
        int width = (int)shape[^1], height = shape.Length > 3 ? (int)shape[^2] : 1;
        int depth = shape.Length > 4 ? (int)shape[^3] : 1;
        int plane = width * height, index = 0;
        var columns = Samples(width, 2 * width);
        var rows = Samples(height, shape.Length > 3 ? 2 * height : 1);
        var layers = Samples(depth, shape.Length > 4 ? 2 * depth : 1);
        for (int frame = 0; frame < input.Length; frame += plane * depth)
        foreach (var z in layers)
        foreach (var y in rows)
        foreach (var x in columns)
        {
            double result = 0;
            for (int corner = 0; corner < 8; ++corner)
            {
                int i = frame + ((corner & 1) == 0 ? x.Low : x.High) +
                    width * ((corner & 2) == 0 ? y.Low : y.High) + plane * ((corner & 4) == 0 ? z.Low : z.High);
                result += input[i] * ((corner & 1) == 0 ? 1 - x.Weight : x.Weight) *
                    ((corner & 2) == 0 ? 1 - y.Weight : y.Weight) * ((corner & 4) == 0 ? 1 - z.Weight : z.Weight);
            }
            output[index++] = (float)result;
        }

        (int Low, int High, double Weight)[] Samples(int from, int to)
        {
            var result = new (int, int, double)[to];
            for (int i = 0; i < to; i++)
            {
                double position = to == 1 ? 0 : sampling == ResizeSampling.LinearAligned
                    ? (double)i * (from - 1) / (to - 1)
                    : Math.Clamp((i + .5) * from / to - .5, 0, from - 1);
                int low = (int)position;
                result[i] = (low, Math.Min(low + 1, from - 1), position - low);
            }
            return result;
        }
    }

    private static bool Compare(OperationKind op, float x, float y) => op switch
    {
        OperationKind.Equal => x == y, OperationKind.Greater => x > y,
        OperationKind.NotEqual => x != y, OperationKind.IsFinite => float.IsFinite(x),
        OperationKind.GreaterOrEqual => x >= y, OperationKind.Less => x < y,
        OperationKind.LessOrEqual => x <= y, OperationKind.IsNaN => float.IsNaN(x),
        OperationKind.IsInf => float.IsInfinity(x), _ => throw new NotSupportedException()
    };

    private void Reference(OperationKind op, byte[] mask, ReadOnlySpan<float> x,
        ReadOnlySpan<float> y, Span<float> output)
    {
        if (op is OperationKind.SoftmaxGradient or OperationKind.LogSoftmaxGradient)
        {
            bool log = op == OperationKind.LogSoftmaxGradient;
            for (int row = 0; row < side; ++row)
            {
                int begin = row * side;
                double reduced = 0;
                for (int i = begin; i < begin + side; ++i)
                    reduced += log ? x[i] : (double)x[i] * y[i];
                for (int i = begin; i < begin + side; ++i)
                    output[i] = (float)(log ? x[i] - Math.Exp(y[i]) * reduced : y[i] * (x[i] - reduced));
            }
            return;
        }
        if (op is >= OperationKind.ReduceSum and <= OperationKind.ReduceSumSquare or
            OperationKind.GlobalAveragePool or OperationKind.GlobalMaxPool or OperationKind.Softmax or OperationKind.LogSoftmax)
        {
            for (int row = 0; row < side; row++)
            {
                var values = x.Slice(row * side, side);
                float reduced = Reduce(op, values);
                if (op is OperationKind.Softmax or OperationKind.LogSoftmax)
                    for (int col = 0; col < side; col++)
                        output[row * side + col] = op == OperationKind.Softmax
                            ? MathF.Exp(values[col]) / reduced : values[col] - MathF.Log(reduced);
                else output[row] = reduced;
            }
            return;
        }
        for (int i = 0; i < output.Length; i++)
        {
            if (op == OperationKind.ChunkConcat)
            {
                int width = (side + 1) / 2;
                int block = i / width;
                int column = block / 2 % 2 * width + i % width;
                output[i] = column >= side ? 0 : (block % 2 == 0 ? x : y)[block / 4 * side + column];
                continue;
            }
            if (op == OperationKind.BlockDiagonal)
            {
                int row = i / (2 * side), column = i % (2 * side);
                output[i] = row < side && column < side ? x[row * side + column] :
                    row >= side && column >= side ? y[(row - side) * side + column - side] : 0;
                continue;
            }
            if (op is OperationKind.AveragePool or OperationKind.MaxPool)
            {
                int start = i / (side / 2) * side * 2 + i % (side / 2) * 2;
                float a = x[start], b = x[start + 1], c = x[start + side], d = x[start + side + 1];
                output[i] = op == OperationKind.AveragePool ? (a + b + c + d) / 4 :
                    MathF.Max(MathF.Max(a, b), MathF.Max(c, d));
                continue;
            }
            if (op == OperationKind.ConvTranspose)
            {
                int row = i / (side + 2), column = i % (side + 2);
                for (int k = 0; k < 9; k++)
                {
                    int r = row - k / 3, c = column - k % 3;
                    if ((uint)r < side && (uint)c < side) output[i] += x[r * side + c] * y[k];
                }
                continue;
            }
            if (op == OperationKind.Conv)
            {
                int start = i / (side - 2) * side + i % (side - 2);
                for (int k = 0; k < 9; k++) output[i] += x[start + k / 3 * side + k % 3] * y[k];
                continue;
            }
            output[i] = op switch
            {
                OperationKind.MeshGrid => x[i % side],
                OperationKind.CartesianProduct => i % 2 == 0 ? x[i / 2 / side] : y[i / 2 % side],
                OperationKind.Stack => i % 2 == 0 ? x[i / 2] : y[i / 2],
                OperationKind.Roll => x[(i / side + side - 1) % side * side + (i + 1) % side],
                OperationKind.Rot90 => x[i % side * side + side - 1 - i / side],
                OperationKind.Concat or OperationKind.FlattenDense => i < x.Length ? x[i] : y[i - x.Length],
                OperationKind.Transpose => x[i % side * side + i / side],
                OperationKind.MatMul or OperationKind.Gemm or OperationKind.Einsum => 1.5f * x[i / side * side + (i + 1) % side],
                OperationKind.Clip => Math.Clamp(x[i], -.25f, .375f),
                OperationKind.Where => mask[i] == 1 ? x[i] : y[i],
                _ => Point(op, x[i], y.IsEmpty ? 0 : y[i])
            };
        }
    }

    private static float Reduce(OperationKind op, ReadOnlySpan<float> row)
    {
        double result = op switch
        {
            OperationKind.ReduceProd => 1,
            OperationKind.GlobalMaxPool or OperationKind.ReduceMin or OperationKind.ReduceMax => row[0],
            _ => 0
        };
        foreach (float x in row)
            result = op switch
            {
                OperationKind.GlobalMaxPool or OperationKind.ReduceMax => Math.Max(result, x),
                OperationKind.ReduceMin => Math.Min(result, x),
                OperationKind.ReduceProd => result * x,
                OperationKind.ReduceL1 => result + Math.Abs(x),
                OperationKind.ReduceL2 or OperationKind.ReduceSumSquare => result + x * x,
                OperationKind.ReduceLogSumExp or OperationKind.Softmax or OperationKind.LogSoftmax => result + Math.Exp(x),
                _ => result + x
            };
        return (float)(op switch
        {
            OperationKind.GlobalAveragePool or OperationKind.ReduceMean => result / row.Length,
            OperationKind.ReduceL2 => Math.Sqrt(result),
            OperationKind.ReduceLogSum or OperationKind.ReduceLogSumExp => Math.Log(result),
            _ => result
        });
    }

    // The fixtures use |x| <= 11/16. The first omitted term is below 5e-10 here.
    internal static float Erf(float x) => (float)ScalarMath.ErrorFunction(x);

    private static double Sigmoid(double x) => 1 / (1 + Math.Exp(-x));

    private static double MishSlope(double x)
    {
        double t = Math.Tanh(Math.Log(1 + Math.Exp(x)));
        return t + x * Sigmoid(x) * (1 - t * t);
    }

    private static double TanhGeluSlope(double x)
    {
        double a = Math.Sqrt(2 / Math.PI);
        double t = Math.Tanh(a * x * (1 + .044715 * x * x));
        return .5 * (1 + t + x * (1 - t * t) * a * (1 + 3 * .044715 * x * x));
    }

    // Sampled only near one. Midpoint integration of the defining hyperbolic integral
    // supplies an independent reference for the two polynomial branches.
    private static float BesselReference(OperationKind kind, float x)
    {
        bool first = kind is OperationKind.BesselK1 or OperationKind.ScaledBesselK1;
        bool scaled = kind is OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1;
        double result = 0;
        for (int i = 0; i < 32; ++i)
        {
            double c = Math.Cosh((i + .5) / 4);
            result += Math.Exp(-x * (scaled ? c - 1 : c)) * (first ? c : 1);
        }
        return (float)(result / 4);
    }

    private static float GaussianSample(float x) => MathF.CopySign(Math.Abs(x) switch
    {
        < .125f => 0,
        < .25f => .125f,
        < .5f => .5f,
        _ => .9375f
    }, x);

    // Independent inverse values of the defining integral at the four probe magnitudes.
    private static float GaussianReference(float x) => MathF.CopySign(Math.Abs(x) switch
    {
        0 => 0,
        .125f => .111235455f,
        .5f => .476936281f,
        .9375f => 1.31715035f,
        _ => throw new InvalidOperationException("Unexpected inverse probability probe.")
    }, x);

    private static float Point(OperationKind op, float x, float y) => op switch
    {
        OperationKind.ThresholdGradient => y <= 0 ? 0 : x,
        OperationKind.LeakyReluGradient => y > 0 ? x : x * .01f,
        OperationKind.HardTanhGradient => y <= -1 || y >= 1 ? 0 : x,
        OperationKind.HardSigmoidGradient => y is > -3 and < 3 ? x / 6 : 0,
        OperationKind.HardSwishGradient => y <= -3 ? 0 : y < 3 ? x * (y / 3 + .5f) : x,
        OperationKind.ShrinkGradient => MathF.Abs(y) <= .5f ? 0 : x,
        OperationKind.SigmoidGradient => x * y * (1 - y),
        OperationKind.TanhGradient => x * (1 - y * y),
        OperationKind.SwishGradient => (float)(x * Sigmoid(y) * (1 + y * (1 - Sigmoid(y)))),
        OperationKind.SoftplusGradient => y > 20 ? x : (float)(x * Sigmoid(y)),
        OperationKind.MishGradient => (float)(x * MishSlope(y)),
        OperationKind.EluGradient => y <= 0 ? x * MathF.Exp(y) : x,
        OperationKind.EluResultGradient => y <= 0 ? x * (y + 1) : x,
        OperationKind.GeluGradient => (float)(x * (.5 * (1 + Erf(y / MathF.Sqrt(2))) +
            y * Math.Exp(-.5 * y * y) / Math.Sqrt(2 * Math.PI))),
        OperationKind.TanhGeluGradient => (float)(x * TanhGeluSlope(y)),
        OperationKind.Abs => MathF.Abs(x), OperationKind.Acos => MathF.Acos(x),
        OperationKind.Acosh => MathF.Acosh(x), OperationKind.Asin => MathF.Asin(x),
        OperationKind.Asinh => MathF.Asinh(x), OperationKind.Atan => MathF.Atan(x),
        OperationKind.Atanh => MathF.Atanh(x), OperationKind.Ceil => MathF.Ceiling(x),
        OperationKind.Cos => MathF.Cos(x), OperationKind.Cosh => MathF.Cosh(x),
        OperationKind.BesselK0 or OperationKind.BesselK1 or OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1 =>
            BesselReference(op, x),
        OperationKind.BesselI0 => (float)FactoryProbe.Bessel(x),
        OperationKind.BesselI1 => (float)FactoryProbe.Bessel(x, first: true),
        OperationKind.ScaledBesselI0 => (float)(Math.Exp(-Math.Abs(x)) * FactoryProbe.Bessel(x)),
        OperationKind.ScaledBesselI1 => (float)(Math.Exp(-Math.Abs(x)) * FactoryProbe.Bessel(x, first: true)),
        OperationKind.InverseErf => GaussianReference(x),
        OperationKind.NormalQuantile => MathF.Sqrt(2) * GaussianReference(2 * x - 1),
        OperationKind.Entropy => -x * MathF.Log(x),
        OperationKind.Erfc => (float)ScalarMath.ErrorFunction(x, complement: true),
        OperationKind.Erfcx => (float)(Math.Exp((double)x * x) * ScalarMath.ErrorFunction(x, complement: true)),
        OperationKind.NormalCdf => (float)(.5 * ScalarMath.ErrorFunction(-x / Math.Sqrt(2), complement: true)),
        OperationKind.LogNormalCdf => (float)Math.Log(.5 * ScalarMath.ErrorFunction(-x / Math.Sqrt(2), complement: true)),
        OperationKind.Erf => Erf(x), OperationKind.Exp => MathF.Exp(x),
        OperationKind.Floor => MathF.Floor(x),
        OperationKind.Identity or OperationKind.Flatten or OperationKind.InactiveDropout => x,
        OperationKind.Log => MathF.Log(x), OperationKind.Neg => -x,
        OperationKind.Log2 => MathF.Log2(x), OperationKind.Log10 => MathF.Log10(x),
        OperationKind.Rsqrt => 1 / MathF.Sqrt(x), OperationKind.Trunc => MathF.Truncate(x),
        OperationKind.Frac => x - MathF.Truncate(x),
        OperationKind.Deg2Rad => (float)(x * Math.PI / 180),
        OperationKind.Rad2Deg => (float)(x * 180d / Math.PI),
        OperationKind.LogSigmoid => (float)-Math.Log(1 + Math.Exp(-x)),
        OperationKind.Sinc => x == 0 ? 1f : (float)(Math.Sin(Math.PI * x) / (Math.PI * x)),
        OperationKind.Logit => (float)Math.Log(Math.Clamp(x, .125, .875) / (1 - Math.Clamp(x, .125, .875))),
        OperationKind.Log1P => (float)Math.Log(1d + x),
        OperationKind.ExpM1 => (float)(Math.Exp(x) - 1),
        OperationKind.XLogY => (float)(x * Math.Log(y)),
        OperationKind.XLog1PY => (float)(x * Math.Log(1d + y)),
        OperationKind.LogAddExp => (float)Math.Log(Math.Exp(x) + Math.Exp(y)),
        OperationKind.LogAddExp2 => (float)Math.Log2(Math.Pow(2, x) + Math.Pow(2, y)),
        OperationKind.Hypot => (float)Math.Sqrt(x * (double)x + y * (double)y),
        OperationKind.Heaviside => x == 0 ? y : x > 0 ? 1 : 0,
        OperationKind.FMin => float.MinNumber(x, y), OperationKind.FMax => float.MaxNumber(x, y),
        OperationKind.Remainder => (float)(x - Math.Floor((double)x / y) * y),
        OperationKind.FloorDivide => (float)Math.Floor((double)x / y),
        OperationKind.TruncateDivide => MathF.Truncate(x / y),
        OperationKind.Reciprocal => 1 / x, OperationKind.Relu => MathF.Max(0, x),
        OperationKind.Round => MathF.Round(x), OperationKind.Sigmoid => 1 / (1 + MathF.Exp(-x)),
        OperationKind.Sign => MathF.Sign(x), OperationKind.Sin => MathF.Sin(x),
        OperationKind.Sinh => MathF.Sinh(x), OperationKind.Softplus => MathF.Log(1 + MathF.Exp(x)),
        OperationKind.Sqrt => MathF.Sqrt(x), OperationKind.Tan => MathF.Tan(x), OperationKind.Tanh => MathF.Tanh(x),
        OperationKind.Add or OperationKind.Sum => x + y, OperationKind.Sub => x - y,
        OperationKind.Mul => x * y, OperationKind.Div => x / y, OperationKind.Pow => MathF.Pow(x, y),
        OperationKind.Max => MathF.Max(x, y), OperationKind.Min => MathF.Min(x, y),
        OperationKind.Elu or OperationKind.Celu => x > 0 ? x : MathF.Exp(x) - 1,
        OperationKind.HardSigmoid => Math.Clamp(0.2f * x + 0.5f, 0, 1),
        OperationKind.HardSwish => x * Math.Clamp(x / 6 + 0.5f, 0, 1),
        OperationKind.LeakyRelu => x >= 0 ? x : 0.01f * x,
        OperationKind.Selu => 1.05070098f * (x > 0 ? x : 1.67326324f * (MathF.Exp(x) - 1)),
        OperationKind.Softsign => x / (1 + MathF.Abs(x)),
        OperationKind.ThresholdedRelu => x > 1 ? x : 0,
        OperationKind.Threshold => x <= .125f ? -.75f : x,
        OperationKind.AddRelu => Math.Max(x + y, 0),
        OperationKind.ReplaceNonFinite => float.IsNaN(x) ? -.25f : float.IsPositiveInfinity(x) ? .5f :
            float.IsNegativeInfinity(x) ? -.75f : x,
        OperationKind.Mish => x * MathF.Tanh(MathF.Log(1 + MathF.Exp(x))),
        OperationKind.Gelu => x * .5f * (1 + Erf(x / MathF.Sqrt(2))),
        OperationKind.Swish => x / (1 + MathF.Exp(-x)),
        OperationKind.Shrink => MathF.Abs(x) > 0.5f ? x : 0,
        OperationKind.Mod => x % y, OperationKind.PRelu => x >= 0 ? x : x * y,
        OperationKind.Mean => (x + y) * 0.5f, _ => throw new NotSupportedException()
    };
}
