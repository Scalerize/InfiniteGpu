using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public static partial class RegionShapes
{
    private static InvalidDataException Invalid() => new("Incompatible operand types, axes or dimensions.");

    public static RotaryLayout Rotation(RotaryEmbedding rotation, TensorSpec[] inputs)
    {
        if (!rotation.Accepts(inputs.Length) || inputs[0].Type != ScalarType.Float32 ||
            inputs[1].Type != ScalarType.Float32 || inputs[2].Type != ScalarType.Float32 ||
            rotation.Indexed && inputs[3].Type != ScalarType.Int64) throw Invalid();
        return rotation.Resolve(inputs[0].Dimensions.AsSpan(), inputs[1].Dimensions.AsSpan(),
            inputs[2].Dimensions.AsSpan(), rotation.Indexed ? inputs[3].Dimensions.AsSpan() : []);
    }

    public static TensorSpec Infer(PortableOperation operation, TensorSpec[] args)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0 || !operation.Accepts(args.Length) || args.Any(a => a is null)) throw Invalid();
        var x = args[0];
        var shape = x.Dimensions.AsSpan();
        int rank = shape.Length;
        var kind = operation.Kind;
        if (args.Any(static a => a.IsLowPrecisionFloat || a.Type == ScalarType.Int16))
            return operation is MatrixRoutine scaled && (scaled.ScaledFloat8 || scaled.Tiled || scaled.MixedPrecision)
                ? new MatrixLayout(scaled, args).Output : throw Invalid();
        if (operation is TensorSeries { Kind: OperationKind.ReduceXor } xor)
            return new SeriesLayout(xor, args).Output;
        if (args.Any(a => a.Type == ScalarType.UInt64))
            return operation is TensorOperation { Kind: OperationKind.Identity } ? x : throw Invalid();
        if (operation is QuantizedTensorOperation encoded) return QuantizedKernel.Shape(encoded, args);
        if (operation is MatrixResultCopy) return x;
        if (operation is TemporalConvolution or ProductGradient or ConvolutionGradient)
            return new AdjointProductLayout(operation, args).Output;
        if (operation is DoubleArithmetic wideArithmetic) return ManagedArithmetic.DoubleShape(wideArithmetic, args);
        if (operation is CounterRandom counter) return CounterGenerator.Shape(counter, args);
        if (operation is SobolSequence digital) return SobolKernel.Shape(digital,args);
        if (operation is FloatDecomposition parts) return ManagedArithmetic.ComponentsShape(parts, x);
        if (operation is TensorRepeats repeated) return new RepeatLayout(repeated, args).Output;
        if (operation is TensorBitCast reinterpret)
        {
            if (x.IsAffineQuantized || !reinterpret.CanRead(x.Type) ||
                rank != 1 && (x.Type == ScalarType.Float64 || reinterpret.Target == ScalarType.Float64)) throw Invalid();
            return new(reinterpret.Target, shape);
        }
        if (args.Any(a => a.IsAffineQuantized || a.Type == ScalarType.Float64))
            throw new NotSupportedException("Affine tensors require a quantization-aware operation.");
        if (operation is ControlFlow control) return control.Resolve(args);
        if (operation is MatrixRoutine routine) return new MatrixLayout(routine, args).Output;
        if (operation is AffineSimulation simulation) return AffineKernel.Shape(simulation, args);
        if (operation is MovingQuantization observer) return ObserverKernel.Shape(observer, args);
        if (operation is SparseIndexTransform sparse) return SparseIndexKernel.Shape(sparse, args);
        if (operation is SparseMatrix sparseMatrix) return SparseMatrixKernel.Shape(sparseMatrix, args);
        if (operation is QuantizationSearch search) return QuantizationBounds.Shape(search, args);
        if (operation is PackedSequence sequence) return PackedRows.Shape(sequence, args);
        if (operation is RaggedBatch ragged) return RaggedKernel.Shape(ragged, args);
        if (operation is WindowedFourier windows) return new WindowedLayout(windows, args).Output;
        if (operation is FourierTransform fourier) return new FourierLayout(fourier, x).Output;
        if (operation is SpectralTransform spectrum) return new SpectralLayout(spectrum, args).Output;
        if (operation is CacheUpdate cacheUpdate) return new CacheLayout(cacheUpdate, args).Output;
        if (operation is DataSelection terminal) return new SelectionLayout(terminal, args).Output;
        if (operation is TopDetection) return DetectionLayout.Resolve(x, args[1]);
        if (operation is DeformableConvolution deformable) return new DeformableLayout(deformable, args).Output;
        if (args.Any(a => a.Type == ScalarType.Complex64))
            throw new NotSupportedException("Complex tensors require a Fourier operation.");
        if (operation is FiniteDifference derivative)
        {
            int samples = derivative.Length(shape);
            if (args.Any(t => t.Type != ScalarType.Float32) || derivative.Coordinates &&
                (args[1].Dimensions.Length != 1 || args[1].Dimensions[0] != samples)) throw Invalid();
            return x;
        }
        if (operation is TensorSeries tensorSeries) return new SeriesLayout(tensorSeries, args).Output;
        if (operation is SpecialArithmetic arithmetic) return ManagedArithmetic.Shape(arithmetic, args);
        if (operation is ConvolutionCombination combinedWindow) return new CombinedConvolutionLayout(combinedWindow, args).Output;
        if (operation is GradientScale scaleStage) return new GradientScaleLayout(scaleStage, args).Output;
        if (operation is OptimizerProjection optimizerProjection) return new OptimizerLayout(optimizerProjection, args).Output;
        if (operation is BatchStage batchStage) return new BatchStageLayout(batchStage, args).Output;
        if (operation is CtcAlignment alignment) return new CtcLayout(alignment, args).Output;
        if (operation is ProbabilityLoss probabilityLoss) return ManagedArithmetic.Shape(probabilityLoss, args);
        if (operation is Histogram histogram) return new HistogramLayout(histogram, args).Output;
        if (operation is MarginObjective margin) return new MarginLayout(margin, args).Output;
        if (operation is SegmentReduction segment) return new SegmentLayout(segment, args).Output;
        if (operation is SampleTransform sampledWords) return ManagedArithmetic.SampleShape(sampledWords, args);
        if (operation is EmbeddingRenorm) return new EmbeddingRenormLayout(args[0], args[1]).Output;
        if (operation is CovarianceMatrix covariance)
        {
            if (x.Type != ScalarType.Float32) throw Invalid();
            int variables = covariance.Extent(shape).Variables;
            return new(ScalarType.Float32, variables == 1 ? [] : [variables, variables]);
        }
        if (operation is MeshCoordinate or SequenceAssembly or ChunkConcatenation or FlatSection or CombinationRows)
            return new AssemblyLayout(operation, args).Output;
        if (operation is TensorOperation { RequireEqualShapes: true } && args.Any(a => !x.Matches(a))) throw Invalid();
        if (operation is MaskedNormalization mask)
        {
            if (x.Type != ScalarType.Float32 || mask.Gradient && !x.Matches(args[1]) ||
                !mask.Safe && (args[^1].Type != ScalarType.Bool || !args[^1].Dimensions.AsSpan().SequenceEqual(shape)))
                throw Invalid();
            _ = Axis(mask.Axis, rank);
            return x;
        }
        if (operation is ClassIndexLoss classification)
        {
            var probabilities = args[classification.Scores];
            var targets = args[classification.Labels];
            var sizes = probabilities.Dimensions.AsSpan();
            if (probabilities.Type != ScalarType.Float32 || targets.Type != ScalarType.Int64 ||
                sizes.Length < 2 || targets.Dimensions.Length != sizes.Length - 1 ||
                targets.Dimensions[0] != sizes[0] || !targets.Dimensions.AsSpan()[1..].SequenceEqual(sizes[2..]) ||
                classification.Weighted && (args[classification.Weights].Type != ScalarType.Float32 ||
                    args[classification.Weights].Dimensions is not [var classes] || classes != sizes[1]))
                throw Invalid();
            if (classification.Gradient)
            {
                if (x.Type != ScalarType.Float32 || !shape.IsEmpty ||
                    args[^1].Type != ScalarType.Float32 || !args[^1].Dimensions.IsEmpty) throw Invalid();
                return probabilities;
            }
            return new(ScalarType.Float32, classification.Reduction == LossReduction.None ? targets.Dimensions.AsSpan() : []);
        }
        if (operation is CumulativeExtremum prefixScan) return new PrefixLayout(prefixScan, x).Output;
        if (operation is FractionalPooling fractions)
            return new FractionalPoolLayout(fractions, args[0], args[1], false).Output;
        if (operation is IndexedPoolAdjoint poolGradient)
            return new IndexedPoolGradientLayout(poolGradient, args[0], args[1], args.Length == 3 ? args[2] : null).Output;
        if (operation is IndexedPooling picked)
            return new IndexedPoolLayout(picked, x).Output;
        if (operation is ActivatedProduct activated)
        {
            if (x.Type != ScalarType.Float32) throw Invalid();
            return Infer(activated.Product, args);
        }
        if (operation is ColumnNorm or NuclearNorm or SliceRenorm)
            return new MatrixNormLayout(operation, x).Output;
        if (operation is PowerBasis basis)
        {
            if (x.Type != ScalarType.Float32 || rank == 0) throw Invalid();
            return new(x.Type, [.. shape, basis.Columns]);
        }
        if (operation is DenseContraction contraction)
            return new ContractionLayout(contraction, args).Output;
        if (operation is SampleLoss sampleLoss)
            return new SampleLossLayout(sampleLoss, args).Output;
        if (operation is DynamicQuantization dynamicQuantization)
        {
            if (x.Type != ScalarType.Float32) throw Invalid();
            return dynamicQuantization.Output switch
            {
                QuantizedPort.Values => new(ScalarType.UInt8, shape),
                QuantizedPort.Scale => new(ScalarType.Float32, []),
                _ => new(ScalarType.UInt8, [])
            };
        }
        if (operation is LinearQuantization quantization)
        {
            var scale = args[1];
            if (scale.Type != ScalarType.Float32 ||
                quantization.HasZeroPoint && !args[2].Dimensions.AsSpan().SequenceEqual(scale.Dimensions.AsSpan()))
                throw Invalid();
            quantization.Channel(shape, scale.Dimensions.AsSpan());
            var type = quantization.Resolve(x.Type, quantization.HasZeroPoint ? args[2].Type : ScalarType.Unknown);
            return new(type, shape);
        }
        if (operation is BitTransform bit)
        {
            if (!bit.Supports(x.Type) || args.Any(a => a.Type != x.Type)) throw Invalid();
            return args.Length == 1 ? x : new(x.Type, Broadcast(shape, args[1].Dimensions.AsSpan()));
        }
        if (operation is RandomSample draw)
        {
            if (!draw.Dimensions.IsEmpty) return new(draw.Type, draw.Dimensions.AsSpan());
            if (x.Type != ScalarType.Float32) throw Invalid();
            if (draw.Distribution == SampleDistribution.Categorical)
                return rank == 2 ? new TensorSpec(draw.Type, [shape[0], draw.Samples]) : throw Invalid();
            return new(draw.Type, shape);
        }
        if (operation is TensorLiteral literal) return new(literal.Type, literal.Dimensions.AsSpan());
        if (operation is SampledAxis sampled)
        {
            if (args.Any(a => a.Type != ScalarType.Float32 || !a.Dimensions.IsEmpty)) throw Invalid();
            return new(ScalarType.Float32, [sampled.Steps]);
        }
        if (operation is ArithmeticRange series) return new(series.Type, [series.Count]);
        if (operation is SignalWindow analysisWindow) return new(ScalarType.Float32, [analysisWindow.Length]);
        if (operation is MelFilterBank bank) return new(ScalarType.Float32, [bank.Bins, bank.Bands]);
        if (operation is DenseFill fill)
        {
            if (x.Type is not (ScalarType.Float32 or ScalarType.Int64 or ScalarType.Bool)) throw Invalid();
            return new(fill.Type, fill.Dimensions.AsSpan());
        }
        if (operation is AxisRange range)
        {
            if (range.Axis < -rank || range.Axis >= rank ||
                x.Type is not (ScalarType.Float32 or ScalarType.Int64 or ScalarType.Bool)) throw Invalid();
            return new(ScalarType.Int64, [shape[(int)(range.Axis < 0 ? range.Axis + rank : range.Axis)]]);
        }
        if (operation is IdentityMatrix eye)
        {
            if (eye.Size is { } size)
            {
                if (rank != 0 || x.Type != ScalarType.Float32) throw Invalid();
                return new(eye.Type!.Value, [size.Rows, size.Columns]);
            }
            if (rank != 2 || x.Type is not (ScalarType.Float32 or ScalarType.Int64)) throw Invalid();
            return new(eye.Type ?? x.Type, shape);
        }
        if (operation is CategoryIndicator indicator)
        {
            if (x.Type != ScalarType.Int64 || rank is < 1 or >= 32 ||
                indicator.Axis < -rank - 1 || indicator.Axis > rank ||
                args.Length == 2 && (args[1].Dimensions is not [2] ||
                    args[1].Type is not (ScalarType.Float32 or ScalarType.Int64))) throw Invalid();
            int axis = (int)(indicator.Axis < 0 ? indicator.Axis + rank + 1 : indicator.Axis);
            return new(args.Length == 1 ? ScalarType.Int64 : args[1].Type,
                [.. shape[..axis], indicator.Depth, .. shape[axis..]]);
        }
        if (operation is RecurrentLayer recurrent) return new RecurrentExecution(recurrent, args).Output;
        if (operation is QuantizedProduct quantized) return new QuantizedLayout(quantized, args).Output;
        if (operation is TensorConversion { Target: ScalarType.Float32 } && x.Type == ScalarType.Int32)
            return new(ScalarType.Float32, shape);
        if (operation is GatherOperation gather) return Gather(gather, x, args[1]);
        if (x.Type is ScalarType.Int32 or ScalarType.Int64 && operation is TensorOperation integer)
        {
            if (kind == OperationKind.Identity) return x;
            if (kind is OperationKind.Add or OperationKind.Sub or OperationKind.Mul)
            {
                if (args.Length != 2 || args[1].Type != x.Type || integer.RequireEqualShapes && !x.Matches(args[1]))
                    throw Invalid();
                return new(x.Type, Broadcast(shape, args[1].Dimensions.AsSpan()));
            }
        }
        if (args.Any(a => a.Type is ScalarType.UInt8 or ScalarType.Int8 or ScalarType.Int32)) throw Invalid();
        if (operation is FakeQuantization or QuantizationGradient)
        {
            if (x.Type != ScalarType.Float32 || operation is QuantizationGradient &&
                (args[1].Type != ScalarType.Bool || !shape.SequenceEqual(args[1].Dimensions.AsSpan()))) throw Invalid();
            return x;
        }
        if (kind == OperationKind.Where)
        {
            if (x.Type != ScalarType.Bool || args[1].Type != args[2].Type ||
                args[1].Type is not (ScalarType.Float32 or ScalarType.Bool or ScalarType.Int64)) throw Invalid();
            return new(args[1].Type, Broadcast(shape, Broadcast(args[1].Dimensions.AsSpan(), args[2].Dimensions.AsSpan())));
        }

        if (operation is TensorExtent measure)
        {
            if (kind == OperationKind.Size) return new(ScalarType.Int64, []);
            int length = measure.Slice(rank).Length;
            if (length == 0) throw Invalid();
            return new(ScalarType.Int64, [length]);
        }
        if (operation is TensorOperation { Kind: OperationKind.Equal or OperationKind.Greater } &&
            x.Type == ScalarType.Int64 && args[1].Type == ScalarType.Int64)
            return new(ScalarType.Bool, Broadcast(shape, args[1].Dimensions.AsSpan()));
        if (operation is TensorConversion conversion)
            return new(conversion.Target ?? args[1].Type, shape);
        if (operation is GatherAdjoint lookup) return new GatherGradientLayout(lookup, args).Output;
        if (operation is SequenceReversal reverse)
        {
            if (rank < 2 || x.Type is not (ScalarType.Float32 or ScalarType.Int64) ||
                args[1].Type != ScalarType.Int64 || args[1].Dimensions is not [var batches] ||
                batches != shape[reverse.BatchAxis]) throw Invalid();
            return x;
        }
        if (operation is SequencePadding sequences)
            return new SequencePaddingLayout(sequences, args).Output;
        if (operation is ProjectedSelfAttention self)
            return new SelfAttentionLayout(self, args).Output;
        if (operation is TransformerEncoder encoder)
            return new EncoderLayout(encoder, args).Attention.Output;
        if (operation is PackedAttentionProjection packedProjection)
            return new AttentionProjectionLayout(packedProjection, args[0], args[1]).Output;
        if (operation is LayerNormAdjoint normGradient)
            return new LayerGradientLayout(normGradient, args).Output;
        if (operation is WeightScaling scaling)
            return new WeightScalingLayout(scaling, args).Output;
        if (operation is VectorMetric metric)
            return new MetricLayout(metric, args).Output;
        if (operation is EmbeddingBagAdjoint reverseBag) return new EmbeddingBagGradientLayout(reverseBag, args).Output;
        if (operation is EmbeddingBag bag) return new EmbeddingBagLayout(bag, x, args[1], args[2]).Output;
        if (operation is OrderStatistic order) return new OrderStatisticLayout(order, x).Output;
        if (operation is TensorQuantile quantile) return new QuantileLayout(quantile, x, args[1]).Output;
        if (operation is MaxUnpooling unpool) return new UnpoolLayout(unpool, x, args[1]).Output;
        if (operation is RoiPooling roi) return new RoiLayout(roi, x, args[1], roi.Interpolated ? args[2] : null).Output;
        if (operation is SortedInsertion) return new InsertionLayout(x, args[1]).Output;
        if (operation is SetMembership membership)
        {
            if (x.Type != args[1].Type || x.Type is not (ScalarType.Float32 or ScalarType.Int64)) throw Invalid();
            int width = x.Type == ScalarType.Int64 ? sizeof(long) : sizeof(float);
            _ = membership.Cost(x.Bytes / width, args[1].Bytes / width, width, rank);
            return new(ScalarType.Bool, shape);
        }
        if (operation is IndexedOperation indexed) return Indexed(indexed, args);
        if (operation is Triangle) return rank >= 2 ? x : throw Invalid();
        if (operation is RotaryEmbedding rotation)
        {
            Rotation(rotation, args);
            return x;
        }
        if (operation is RecurrentAdjoint sequenceAdjoint)
            return new RecurrentAdjointLayout(sequenceAdjoint,args).Output;
        if (operation is RecurrentCellStep cellStep)
            return new RecurrentCellLayout(cellStep, args).Output;
        if (operation is AttentionResult attentionResult)
            return new AttentionResultLayout(attentionResult, args).Output;
        if (operation is Attention attention)
        {
            var geometry = AttentionLayout.Resolve(attention, args).Geometry;
            return new(ScalarType.Float32, attention.ReturnWeights
                ? [geometry.Batch, geometry.Heads, geometry.Queries, geometry.Total] : geometry.Output);
        }
        if (operation is EinsteinSum sum)
        {
            if (args.Any(input => input.Type != ScalarType.Float32)) throw Invalid();
            var dimensions = sum.Equation.Resolve(Array.ConvertAll(args, a => a.Dimensions.ToArray())).Dimensions;
            return new(ScalarType.Float32, dimensions);
        }
        if (operation is TensorTiling tile) return new(x.Type, tile.OutputShape(shape));
        if (operation is CumulativeScan scan)
        {
            if (scan.Axis < -rank || scan.Axis >= rank ||
                x.Type != ScalarType.Float32 && (scan.Wide || x.Type != ScalarType.Int64)) throw Invalid();
            if (scan is CumulativeProduct product) _ = product.Length(x.Dimensions.AsSpan());
            return x;
        }
        if (kind == OperationKind.Identity && x.Type == ScalarType.Int64) return x;
        if (operation is ShapeTransform view && x.Type is ScalarType.Int64 or ScalarType.Bool)
            return Transform(view, x);
        if (operation is StatisticalReduction stats)
        {
            if (x.Type != ScalarType.Float32 && !(stats.Logical && x.Type == ScalarType.Bool)) throw Invalid();
            var aggregate = stats.Elementwise
                ? new TensorSpec(ScalarType.Bool, shape)
                : Reduced(stats.Logical ? ScalarType.Bool : ScalarType.Float32, shape, stats.Axes.AsSpan(), stats.KeepDimensions);
            if (stats.Centered) _ = stats.Divisor(x.Bytes / aggregate.Bytes);
            return aggregate;
        }
        if (x.Type == ScalarType.Int64 || args.Any(a => a.Type != x.Type)) throw Invalid();
        if (kind is OperationKind.Not or OperationKind.And or OperationKind.Or or OperationKind.Xor)
        {
            if (x.Type != ScalarType.Bool) throw Invalid();
        }
        else if (x.Type != ScalarType.Float32 && kind is not (OperationKind.Identity or OperationKind.Transpose or
            OperationKind.Equal or OperationKind.Concat or OperationKind.Flatten)) throw Invalid();

        switch (operation)
        {
            case AxisOperation { Kind: OperationKind.Stack } stack:
                int inserted = Axis(stack.Axis, rank + 1);
                if (rank == 32 || args.Any(a => !x.Matches(a))) throw Invalid();
                return new(x.Type, [.. shape[..inserted], args.Length, .. shape[inserted..]]);
            case QuarterTurn turn:
                var plane = turn.Axes(rank);
                if (!turn.SwapsAxes) return x;
                var rotated = shape.ToArray();
                (rotated[plane.First], rotated[plane.Second]) = (rotated[plane.Second], rotated[plane.First]);
                return new(x.Type, rotated);
            case TensorRoll roll:
                _ = new RollLayout(roll, x);
                return x;
            case GridAdjoint spatialGradient:
                return new GridAdjointLayout(spatialGradient, args).Output;
            case GridSampling gridSample:
                return new(x.Type, gridSample.Resolve(shape, args[1].Dimensions.AsSpan()));
            case AffineGrid transform:
                return new(x.Type, AffineGrid.Dimensions(shape, transform.Size.AsSpan()));
            case ImageColumns patches:
                return new ColumnLayout(patches, x).Output;
            case PaddingGradient reversePadding:
                return new PaddingGradientLayout(reversePadding, x, args[1]).Source;
            case SlidingWindow window:
                return new WindowLayout(window, x).Output;
            case MatrixDiagonal diagonal:
                return new DiagonalLayout(diagonal, args).Output;
            case InactiveDropout:
                return x;
            case GatedLinearUnit gate:
                var sample = args[gate.SampleIndex];
                int split = Axis(gate.Axis, sample.Dimensions.Length);
                var reduced = sample.Dimensions.ToArray();
                if (sample.Type != ScalarType.Float32 || reduced[split] % 2 != 0) throw Invalid();
                reduced[split] /= 2;
                var half = new TensorSpec(sample.Type, reduced);
                if (kind == OperationKind.GluGradientTangent)
                    return args[0].Matches(sample) && args[1].Matches(half) && args[3].Matches(half) &&
                        args[4].Matches(sample) ? sample : throw Invalid();
                if (gate.SampleIndex == 1 && !half.Matches(x) ||
                    kind == OperationKind.GluTangent && !args[2].Matches(sample)) throw Invalid();
                return kind == OperationKind.GluGradient ? sample : half;
            case RegressionLoss loss:
                var samples = args[^2];
                if (samples.Type != ScalarType.Float32 || !samples.Matches(args[^1])) throw Invalid();
                if (!loss.Gradient) return loss.Reduction == LossReduction.None ? samples : new(x.Type, []);
                if (loss.Reduction == LossReduction.None ? !x.Matches(samples) : rank != 0) throw Invalid();
                return samples;
            case AffineProduct product:
                return ProductShape(product, shape, args);
            case ActivationGradient:
                return x.Matches(args[1]) && (args.Length == 2 || x.Matches(args[2])) ? x : throw Invalid();
            case OrthogonalPolynomial:
                return args.Length == 1 ? x : new(x.Type, Broadcast(shape, args[1].Dimensions.AsSpan()));
            case ScaledAddition { ScaleCount: > 0 } addition when
                args[3].Type != ScalarType.Float32 || args[3].Dimensions is not [var slotsInVector] || slotsInVector != addition.ScaleCount:
                throw Invalid();
            case TensorOperation when kind is OperationKind.PReluGradient or OperationKind.PReluSlopeGradient:
                if (!x.Matches(args[1]) || args[2].Type != ScalarType.Float32 ||
                    !shape.SequenceEqual(Broadcast(shape, args[2].Dimensions.AsSpan()))) throw Invalid();
                return x;
            case ScaledAddition:
            case TensorOperation when kind is OperationKind.Lerp or OperationKind.TensorClamp:
                return new(x.Type, Broadcast(shape, Broadcast(args[1].Dimensions.AsSpan(), args[2].Dimensions.AsSpan())));
            case Normalization normalization:
                return Normalize(normalization, args);
            case BatchStatistics batch:
                return new BatchStatisticsLayout(batch, args).Output;
            case GroupNormAdjoint groupGradient:
                return new GroupLayout(groupGradient, args).Output;
            case ChannelNormalization { Groups: not null } groupNorm:
                return new GroupLayout(groupNorm, args).Output;
            case ChannelNormalization channels:
                if (rank < 3 || !args[1].Dimensions.AsSpan().SequenceEqual([shape[1]]) ||
                    !args[2].Dimensions.AsSpan().SequenceEqual([shape[1]])) throw Invalid();
                long groups = channels.Groups ?? shape[1];
                if (shape[1] % groups != 0 || x.Bytes / sizeof(float) / shape[0] / groups < 2) throw Invalid();
                return x;
            case ShapeTransform transform:
                return Transform(transform, x);
            case SliceOperation slice:
                return new(x.Type, slice.OutputShape(shape));
            case SliceUpdate update:
                return new SliceUpdateLayout(update, args).Output;
            case ChannelRearrangement rearrangement:
                return new(x.Type, rearrangement.OutputShape(shape));
            case TensorPadding padding:
                return new(x.Type, padding.OutputShape(shape));
            case ResizeAdjoint adjoint:
                if (!shape.SequenceEqual(adjoint.OutputShape.AsSpan())) throw Invalid();
                return new(x.Type, adjoint.InputShape.AsSpan());
            case ResizeOperation resize:
                return new(x.Type, resize.OutputShape(shape));
            case SignedInfinity:
                return new(ScalarType.Bool, shape);
            case NumericMask:
                return new(x.Type, Broadcast(shape, args[1].Dimensions.AsSpan()));
            case Gelu or Swish or ActivationOperation or LogOdds or NonFiniteReplacement or ValueThreshold:
                return x;
            case Clip:
                if (args.Skip(1).Any(a => !a.Dimensions.IsEmpty)) throw Invalid();
                return x;
            case LocalResponseNormalization response:
                if (rank != 4 || response.Size > shape[1]) throw Invalid();
                return x;
            case LpNormalization vectorNorm:
                _ = Axis(vectorNorm.Axis, rank);
                return x;
            case MeanVarianceNormalization centered:
                if (!centered.SupportsRank(rank)) throw Invalid();
                return x;
            case AveragePoolAdjoint averageGradient:
                return new AverageGradientLayout(averageGradient, x, args[1]).Source;
            case SpatialPooling pool:
                return new(x.Type, pool.OutputShape(shape));
            case Gemm gemm:
                var b = args[1].Dimensions;
                if (rank != 2 || b.Length != 2 ||
                    shape[gemm.TransposeLeft ? 0 : 1] != b[gemm.TransposeRight ? 1 : 0]) throw Invalid();
                long[] matrix = [shape[gemm.TransposeLeft ? 1 : 0], b[gemm.TransposeRight ? 0 : 1]];
                if (gemm.HasBias && !matrix.AsSpan().SequenceEqual(Broadcast(matrix, args[2].Dimensions.AsSpan())))
                    throw Invalid();
                return new(x.Type, matrix);
            case GlobalLpPooling when rank > 5:
                throw Invalid();
            case GlobalLpPooling:
            case TensorOperation when kind is OperationKind.GlobalAveragePool or OperationKind.GlobalMaxPool:
                if (rank < 3) throw Invalid();
                var pooled = shape.ToArray();
                pooled.AsSpan(2).Fill(1);
                return new(x.Type, pooled);
            case TensorOperation when kind == OperationKind.PRelu:
            case TensorOperation when kind == OperationKind.ExpandLike:
                if (!shape.SequenceEqual(Broadcast(shape, args[1].Dimensions.AsSpan()))) throw Invalid();
                return x;
            case TensorOperation when kind is OperationKind.Mean or OperationKind.Sum or
                OperationKind.Max or OperationKind.Min:
                var extent = shape.ToArray();
                for (int j = 1; j < args.Length; j++) extent = Broadcast(extent, args[j].Dimensions.AsSpan());
                return new(x.Type, extent);
            case ConvolutionOperation conv:
                var output = conv.OutputShape(shape, args[1].Dimensions.AsSpan());
                if (conv.HasBias && !args[2].Dimensions.AsSpan().SequenceEqual([output[1]])) throw Invalid();
                return new(x.Type, output);
            case RankedSelection selection:
                return new(selection.Indices ? ScalarType.Int64 : x.Type, selection.OutputShape(shape));
            case ExtremumValue extremum:
                return new(ScalarType.Float32, extremum.Positions.OutputShape(shape));
            case IndexReduction index:
                return new(ScalarType.Int64, index.OutputShape(shape));
            case Reduction reduction:
                return Reduced(x.Type, shape, reduction.Axes.AsSpan(), reduction.KeepDimensions);
            case Transpose transpose:
                if (transpose.Permutation.Length != rank) throw Invalid();
                return new(x.Type, transpose.Permutation.Select(i => x.Dimensions[(int)i]).ToArray());
            case AxisOperation axisOp:
                int selected = axisOp.Axis == rank && kind == OperationKind.Flatten ? rank : Axis(axisOp.Axis, rank);
                if (axisOp.IsSoftmaxGradient && !x.Matches(args[1])) throw Invalid();
                if (kind == OperationKind.Flatten)
                    return new(x.Type, [Product(shape[..selected]), Product(shape[selected..])]);
                if (kind != OperationKind.Concat) return x;
                var concat = shape.ToArray();
                for (int j = 1; j < args.Length; j++)
                {
                    var next = args[j].Dimensions.AsSpan();
                    if (next.Length != rank) throw Invalid();
                    for (int k = 0; k < rank; k++)
                        if (k != selected && next[k] != shape[k]) throw Invalid();
                    concat[selected] = checked(concat[selected] + next[selected]);
                }
                return new(x.Type, concat);
            case MatrixPower:
            case TensorOperation when kind == OperationKind.Det:
                if (rank < 2 || shape[^1] != shape[^2]) throw Invalid();
                return kind == OperationKind.Det ? new(x.Type, shape[..^2]) : x;
            case TensorOperation when kind == OperationKind.MatMul:
                return new(x.Type, TensorDimensions.MatMul(shape, args[1].Dimensions.AsSpan()) ?? throw Invalid());
            case TensorOperation:
                ScalarType element = kind is >= OperationKind.Equal and <= OperationKind.LessOrEqual or
                    OperationKind.IsNaN or OperationKind.IsInf or OperationKind.IsFinite or OperationKind.NotEqual
                    ? ScalarType.Bool : x.Type;
                return args.Length == 1 ? element == x.Type ? x : new(element, shape)
                    : new(element, Broadcast(shape, args[1].Dimensions.AsSpan()));
            default:
                throw new NotSupportedException("Unknown operation.");
        }
    }

    private static TensorSpec ProductShape(AffineProduct product, ReadOnlySpan<long> left, TensorSpec[] args)
    {
        var right = args[1].Dimensions.AsSpan();
        long[] output;
        if (product.Outer)
        {
            if (left.Length != 1 || right.Length != 1) throw Invalid();
            output = [left[0], right[0]];
        }
        else if (product.Kind == OperationKind.AddMatrixVector)
        {
            if (left.Length != 2 || right.Length != 1 || left[1] != right[0]) throw Invalid();
            output = [left[0]];
        }
        else
        {
            // These ATen contracts require equal batch sizes, even if MatMul would broadcast.
            if (left.Length != 3 || right.Length != 3 || left[0] != right[0] || left[2] != right[1]) throw Invalid();
            output = product.Kind == OperationKind.AddBatchSum
                ? [left[1], right[2]] : [left[0], left[1], right[2]];
            if (product.Kind == OperationKind.AddBatchSum &&
                left[0] * left[1] * right[2] > int.MaxValue / sizeof(float)) throw Invalid();
        }
        if (product.HasAddend && !output.AsSpan().SequenceEqual(Broadcast(output, args[2].Dimensions.AsSpan())))
            throw Invalid();
        return new(ScalarType.Float32, output);
    }

    private static TensorSpec Reduced(ScalarType type, ReadOnlySpan<long> shape,
        ReadOnlySpan<long> axes, bool keepDimensions)
    {
        int rank = shape.Length;
        Span<bool> reduced = stackalloc bool[rank];
        reduced.Fill(axes.IsEmpty);
        foreach (long raw in axes)
        {
            int axis = Axis(raw, rank);
            if (reduced[axis]) throw Invalid();
            reduced[axis] = true;
        }
        Span<long> dimensions = stackalloc long[rank];
        int n = 0;
        for (int i = 0; i < rank; i++)
            if (!reduced[i]) dimensions[n++] = shape[i];
            else if (keepDimensions) dimensions[n++] = 1;
        return new(type, dimensions[..n]);
    }

    private static int Axis(long value, int rank) =>
        value < -rank || value >= rank ? throw Invalid() : (int)(value < 0 ? value + rank : value);

    private static long Product(ReadOnlySpan<long> dimensions)
    {
        long result = 1;
        foreach (long size in dimensions) result = checked(result * size);
        return result;
    }

    private static long[] Broadcast(ReadOnlySpan<long> left, ReadOnlySpan<long> right) =>
        TensorDimensions.Broadcast(left, right) ?? throw Invalid();
}
