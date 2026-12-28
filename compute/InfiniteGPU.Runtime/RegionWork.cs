using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Runtime;

/// <summary>Scalar work estimate from resolved shapes. A planning hint, never a billing unit.</summary>
public static class RegionWork
{
    public static long Estimate(TensorRegion region) => Estimate(region, out _);

    public static long Estimate(TensorRegion region, out Fp32Workload arithmetic)
    {
        arithmetic = default;
        long total = 0;
        for (int i = 0; i < region.Steps.Length; i++)
        {
            bool projected = region.Steps[i].Operation is ProjectedSelfAttention or TransformerEncoder or
                RecurrentLayer or RecurrentAdjoint;
            var geometry = projected ? ProjectionCost(region, i) : default;
            long work = projected ? geometry.Work : EstimateStep(region, i);
            // Validated FP32 tensors each fit in Int32 bytes, but a long chain of large
            // batched matrix products can exceed Int64 when their estimates are added.
            if (work >= long.MaxValue - total)
            {
                arithmetic = default;
                return long.MaxValue;
            }
            var kind = region.Steps[i].Operation.Kind;
            if (kind is OperationKind.MatMul or OperationKind.Gemm or OperationKind.Conv or
                OperationKind.ConvTranspose or OperationKind.Attention &&
                region.Values[region.InputCount + i].Type == ScalarType.Float32)
                arithmetic = arithmetic.Add(kind.ToString(), work);
            if (projected)
                arithmetic = arithmetic.Add(nameof(OperationKind.MatMul), geometry.Products)
                    .Add(nameof(OperationKind.Attention), geometry.AttentionWork);
            // Account only the GEMM/MatMul portion of a composite. Other scalar
            // work remains in the total without borrowing a matrix timing.
            var step = region.Steps[i];
            long cells = Elements(region.Values[region.InputCount + i]);
            switch (step.Operation)
            {
                case DenseContraction { Kind: OperationKind.MultiDot }:
                    arithmetic = arithmetic.Add(nameof(OperationKind.MatMul), work);
                    break;
                case DenseContraction { Kind: OperationKind.BilinearProduct }:
                    arithmetic = arithmetic.Add(nameof(OperationKind.MatMul),
                        work - (step.Inputs.Length == 4 ? cells : 0));
                    break;
                case ActivatedProduct activation:
                    arithmetic = arithmetic.Add(nameof(OperationKind.Gemm),
                        work - (activation.UseGelu ? 6 : 1) * cells);
                    break;
                case VectorMetric { UseProduct: true }:
                    long width = region.Values[step.Inputs[0]].Dimensions[^1] + 2;
                    arithmetic = arithmetic.Add(nameof(OperationKind.MatMul), 2 * width * cells);
                    break;
            }
            total += work;
        }
        return total;
    }

    private static (long Work, long Products, long AttentionWork) ProjectionCost(TensorRegion region, int i)
    {
        var step = region.Steps[i];
        var inputs = step.Inputs.Select(s => region.Values[s]).ToArray();
        if (step.Operation is RecurrentAdjoint sequenceAdjoint)
        {
            if (region.SharesRecurrentAdjoint(i)) return default;
            var layout = new RecurrentAdjointLayout(sequenceAdjoint,inputs);
            return (layout.Work,layout.Products,0);
        }
        if (step.Operation is RecurrentLayer recurrent)
        {
            if (region.SharesRecurrent(i)) return default;
            var layer = new RecurrentExecution(recurrent, inputs);
            return (layer.Work, layer.Products, 0);
        }
        if (step.Operation is TransformerEncoder encoder)
        {
            var layout = new EncoderLayout(encoder, inputs);
            return (layout.Work, layout.Products, layout.Attention.AttentionWork);
        }
        var self = new SelfAttentionLayout((ProjectedSelfAttention)step.Operation, inputs,
            region.SharesSelfAttention(i));
        return (self.Work, self.Products, self.AttentionWork);
    }

    internal static long EstimateStep(TensorRegion region, int index)
    {
        var step = region.Steps[index];
        var left = region.Values[step.Inputs[0]];
        long count = Elements(region.Values[region.InputCount + index]);
        return step.Operation switch
        {
            ControlFlow control => control.Work,
            TemporalConvolution or ProductGradient or ConvolutionGradient =>
                new AdjointProductLayout(step.Operation, [..step.Inputs.Select(s => region.Values[s])]).Work,
            DataSelection selected => region.SharesSelection(index) ? 0 :
                new SelectionLayout(selected, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            RandomSample { Distribution: SampleDistribution.Categorical } =>
                checked(5 * Elements(left) + count * (1 + System.Numerics.BitOperations.Log2((uint)left.Dimensions[1]))),
            RandomSample { Distribution: SampleDistribution.Normal } => 10 * count,
            RandomSample => 4 * count,
            SampleTransform transform => (transform.Law switch
            {
                SampleLaw.Gaussian => 14,
                SampleLaw.Permutation => 4,
                SampleLaw.StandardGamma or SampleLaw.Dirichlet => 64,
                SampleLaw.Binomial or SampleLaw.Poisson => 96,
                SampleLaw.Multinomial => 16 + (3 * left.Dimensions[^1] + (long)transform.First - 1) / (long)transform.First,
                SampleLaw.RandomActivation or SampleLaw.RandomSlope => 5,
                SampleLaw.LogNormal => 16,
                SampleLaw.Exponential or SampleLaw.Geometric or SampleLaw.Cauchy => 16,
                _ => 4
            }) * count,
            DoubleArithmetic real => (real.Function is DoubleFunction.Copy or DoubleFunction.Convert ? 1 : 32) * count,
            CounterRandom => checked(32L * count),
            SobolSequence sobol => sobol.Work,
            FloatDecomposition => 9L * count,
            TensorRepeats repeated => new RepeatLayout(repeated, [..step.Inputs.Select(s => region.Values[s])]).Work,
            QuantizedTensorOperation { Function: AffineFunction.RowOffsets } => left.Bytes - left.ParameterBytes + count,
            QuantizedTensorOperation encoded => QuantizedKernel.Work(encoded, region.Values[region.InputCount + index]),
            TransposedConvolution or Convolution or Gemm or { Kind: OperationKind.MatMul } =>
                EstimateDense(step.Operation, left, region.Values[step.Inputs[1]], region.Values[region.InputCount + index]),
            EinsteinSum sum => sum.Equation.Resolve(step.Inputs.Select(id => region.Values[id].Dimensions.ToArray()).ToArray()).Work,
            RankedSelection selection => region.IsPairedIndex(index) ? 0 :
                Elements(left) * (2L + System.Numerics.BitOperations.Log2((uint)selection.Count) +
                    (selection.NaNsHigh ? 6 : 0)),
            ExtremumValue => 5 * Elements(left) + 4 * count,
            IndexReduction when region.IsPairedExtremum(index) => 0,
            IndexReduction { PreferNaN: true } => 5 * Elements(left) + 2 * count,
            StatisticalReduction { ReturnMean: true } mean => region.IsPairedMean(index)
                ? (mean.KeepDimensions ? count : 2 * count)
                : 2 * Elements(left) + count,
            StatisticalReduction { Centered: true } => 4 * Elements(left) + 2 * count,
            StatisticalReduction { Kind: OperationKind.NaNMean } => 5 * Elements(left) + 2 * count,
            StatisticalReduction => 3 * Elements(left) + count,
            CumulativeScan { Wide: true } => 3 * count,
            CumulativeProduct => 2 * count,
            OrthogonalPolynomial { Degree: 0 } => count + left.Dimensions.Length,
            Reduction or IndexReduction => Elements(left),
            CategoryIndicator { Policy: LabelPolicy.IgnoreNegative } => count + 2 * Elements(left),
            EmbeddingBagAdjoint reverseBag =>
                new EmbeddingBagGradientLayout(reverseBag, step.Inputs.Select(i => region.Values[i]).ToArray()).Work,
            EmbeddingBag bag => region.SharesBag(index) ? 0 : new EmbeddingBagLayout(bag, left,
                region.Values[step.Inputs[1]], region.Values[step.Inputs[2]]).Work,
            OrderStatistic order => region.SharesOrder(index) ? 0 : new OrderStatisticLayout(order, left).Work,
            TensorQuantile quantile => new QuantileLayout(quantile, left, region.Values[step.Inputs[1]]).Work,
            MaxUnpooling unpool => new UnpoolLayout(unpool, left, region.Values[step.Inputs[1]]).Work,
            RoiPooling roi => new RoiLayout(roi, left, region.Values[step.Inputs[1]],
                roi.Interpolated ? region.Values[step.Inputs[2]] : null).Work,
            SortedInsertion => new InsertionLayout(left, region.Values[step.Inputs[1]]).Work,
            SetMembership membership => membership.Cost((int)count,
                (int)Elements(region.Values[step.Inputs[1]]), left.Type == ScalarType.Int64 ? 8 : 4, left.Dimensions.Length).Work,
            GatherAdjoint lookup => new GatherGradientLayout(lookup,
                step.Inputs.Select(slot => region.Values[slot]).ToArray()).Work,
            IndexedOperation { Kind: OperationKind.ScatterElements } scatter =>
                count + Elements(RegionShapes.ScatterWindow(scatter, left, region.Values[step.Inputs[1]])) *
                    (1 + (scatter.AxisVector ? 1 : 0) + (scatter.ScalarUpdate ? 1 : 0)),
            IndexedOperation { CoordinateColumns: > 0 } gather =>
                count + Elements(region.Values[step.Inputs[1]]) * (2L * gather.CoordinateColumns) +
                    (gather.Kind == OperationKind.GatherND ? 0 : Elements(region.Values[step.Inputs[^1]])),
            IndexedOperation { Kind: not OperationKind.GatherND } =>
                count + Elements(region.Values[step.Inputs[2]]),
            LpPooling lp => checked(count * (1 + 3 * lp.Axes.Aggregate(1L, (n, axis) => n * axis.Kernel))),
            GlobalLpPooling => 3 * Elements(left) + count,
            LocalResponseNormalization response => checked(count * (2 * response.Size + 4)),
            LpNormalization => 4 * count,
            MeanVarianceNormalization => 9 * count,
            Pooling pool => count * pool.Axes.Aggregate(1L, (n, axis) => n * axis.Kernel),
            AveragePoolAdjoint averageGradient => new AverageGradientLayout(averageGradient, left,
                region.Values[step.Inputs[1]]).Work,
            ResizeAdjoint adjoint => adjoint.Cost(left.Bytes).Work,
            FilteredResize filtered => filtered.Cost(left.Bytes, false).Work,
            LinearResize linear => ((2L << (linear.Rank - 2)) - 1) * count,
            MaskedNormalization mask => (mask.Safe ? 10 : 6) * count,
            GridSampling gridSample => count * (3 * gridSample.Taps + gridSample.Rank - 2) +
                Elements(region.Values[step.Inputs[1]]) * (gridSample.Padding == GridPadding.Reflection ? 10 : 3),
            AffineGrid transform => count * (2 * transform.Size.Length - 4),
            GridAdjoint spatialGradient =>
                new GridAdjointLayout(spatialGradient, step.Inputs.Select(s => region.Values[s]).ToArray()).Work,
            AxisOperation { IsSoftmaxGradient: true } => 4 * count,
            FiniteDifference derivative => count * (derivative.Coordinates ? 24 : 14),
            SampledAxis sampling => count * (sampling.Kind == OperationKind.LinearSpace ? 7 : 20),
            TensorSeries series => new SeriesLayout(series, step.Inputs.Select(s => region.Values[s]).ToArray()).Work,
            SpecialArithmetic arithmetic => arithmetic.WorkPerElement * count,
            CovarianceMatrix covariance => covariance.Cost(region.Values[step.Inputs[0]].Dimensions.AsSpan()).Work,
            CtcAlignment alignment => new CtcLayout(alignment, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            Histogram histogram => region.SharesGrid(index) ? 5L * count :
                new HistogramLayout(histogram, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            MarginObjective margin => new MarginLayout(margin, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            SegmentReduction segment => new SegmentLayout(segment, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            EmbeddingRenorm => new EmbeddingRenormLayout(left, region.Values[step.Inputs[1]]).Work,
            ProbabilityLoss probability => (probability.Gradient ? 12L : 25L) *
                Elements(region.Values[step.Inputs[probability.Gradient ? 1 : 0]]),
            MeshCoordinate or SequenceAssembly or ChunkConcatenation or FlatSection or CombinationRows => new AssemblyLayout(step.Operation,
                [.. step.Inputs.Select(i => region.Values[i])]).Work,
            AxisOperation { Kind: OperationKind.Stack } => 2 * count,
            TensorRoll roll => new RollLayout(roll, left).Work,
            QuarterTurn turn => turn.SwapsAxes ? 2 * count : count,
            ClassIndexLoss classification => classification.Work(region.Values[step.Inputs[classification.Scores]].Bytes,
                region.Values[step.Inputs[classification.Labels]].Bytes),
            ImageColumns patches => new ColumnLayout(patches, left).Work,
            PaddingGradient reversePadding =>
                new PaddingGradientLayout(reversePadding, left, region.Values[step.Inputs[1]]).Work,
            SlidingWindow window => new WindowLayout(window, left).Work,
            MatrixDiagonal diagonal => new DiagonalLayout(diagonal, step.Inputs.Select(i => region.Values[i]).ToArray()).Work,
            GatedLinearUnit gate => gate.IntermediateElements(region.Values[step.Inputs[gate.SampleIndex]].Bytes) + count,
            CumulativeExtremum prefixScan => region.SharesPrefix(index) ? 0 :
                new PrefixLayout(prefixScan, left, region.SharesPrefix(index + 1)).Work,
            IndexedPoolAdjoint poolGradient => new IndexedPoolGradientLayout(poolGradient, left,
                region.Values[step.Inputs[1]], step.Inputs.Length == 3 ? region.Values[step.Inputs[2]] : null).Work,
            FractionalPooling fractions => region.SharesIndexedPool(index) ? 0 :
                new FractionalPoolLayout(fractions, left, region.Values[step.Inputs[1]], region.SharesIndexedPool(index + 1)).Work,
            IndexedPooling picked => region.SharesIndexedPool(index) ? 0 :
                new IndexedPoolLayout(picked, left, region.SharesIndexedPool(index + 1)).Work,
            ActivatedProduct activated => count * (2 * left.Dimensions[1] + (activated.UseGelu ? 7 : 2)),
            ColumnNorm or NuclearNorm or SliceRenorm => new MatrixNormLayout(step.Operation, left).Work,
            PowerBasis basis => Elements(left) * (basis.Columns - 2) + count,
            DenseContraction product => new ContractionLayout(product, step.Inputs.Select(s => region.Values[s]).ToArray()).Work,
            SampleLoss objective => new SampleLossLayout(objective, step.Inputs.Select(s => region.Values[s]).ToArray()).Work,
            RegressionLoss loss => loss.Work(region.Values[step.Inputs[^1]].Bytes),
            AffineProduct product => ProductWork(product, left, count,
                product.HasAddend ? Elements(region.Values[step.Inputs[2]]) : 0),
            Normalization when region.SharesNormalization(index) => 0,
            Normalization { HasScale: false } unit => 8 * Elements(left) + Elements(RegionShapes.UnitScale(unit, left)),
            ProjectedSelfAttention or TransformerEncoder => ProjectionCost(region, index).Work,
            SliceUpdate update => new SliceUpdateLayout(update, step.Inputs.Select(s => region.Values[s]).ToArray()).Work,
            SequenceReversal => count,
            SequencePadding sequences => new SequencePaddingLayout(sequences,
                step.Inputs.Select(s => region.Values[s]).ToArray()).Work,
            PackedAttentionProjection qkv => new AttentionProjectionLayout(qkv, left,
                region.Values[step.Inputs[1]], region.SharesPackedAttention(index)).Work,
            LayerNormAdjoint normGradient => new LayerGradientLayout(normGradient,
                step.Inputs.Select(slot => region.Values[slot]).ToArray(), region.SharesNormalization(index)).Work,
            Normalization => 8 * Elements(left),
            BatchStage batchStage => region.SharesNormalization(index) ? 0 :
                new BatchStageLayout(batchStage, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            BatchStatistics batch => new BatchStatisticsLayout(batch,
                step.Inputs.Select(s => region.Values[s]).ToArray(), region.FirstGroupProjection(index)).Work,
            ChannelNormalization { Groups: not null } group => new GroupLayout(group,
                step.Inputs.Select(s => region.Values[s]).ToArray(), region.FirstGroupProjection(index)).Work,
            GroupNormAdjoint gradient => new GroupLayout(gradient,
                step.Inputs.Select(s => region.Values[s]).ToArray(), region.SharesNormalization(index)).Work,
            VectorMetric metric => new MetricLayout(metric, step.Inputs.Select(s => region.Values[s]).ToArray()).Work,
            WeightScaling weights => new WeightScalingLayout(weights,
                step.Inputs.Select(s => region.Values[s]).ToArray(), region.SharesNormalization(index)).Work,
            ChannelNormalization => 8 * count,
            { Kind: OperationKind.NotEqual } => 2 * count,
            { Kind: OperationKind.IsFinite } => 4 * count,
            QuantizedProduct q => count * (2L * QuantizedLayout.CountTerms(q, left, region.Values[step.Inputs[q.Right]]) +
                (q.Window?.HasBias == true ? 1 : 0) + (q.Rescale ? 3 : 0)),
            DynamicQuantization => region.SharesQuantization(index) ? 0 : 6L * Elements(left) + 5,
            LinearQuantization q => (q.Quantize ? 4 : 2) * count,
            FakeQuantization => 8 * count,
            QuantizationGradient => 2 * count,
            RotaryEmbedding rotation => 3 * (rotation.Channels == 0 ? count :
                count / left.Dimensions[^1] * (left.Dimensions.Length == 3 ? rotation.Heads!.Value : 1) * rotation.Channels),
            RecurrentLayer layer => region.SharesRecurrent(index) ? 0 :
                new RecurrentExecution(layer, step.Inputs.Select(id => region.Values[id]).ToArray()).Work,
            ConvolutionCombination combinedWindow =>
                new CombinedConvolutionLayout(combinedWindow, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            GradientScale scaleStage => new GradientScaleLayout(scaleStage, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            OptimizerProjection optimizerProjection => region.SharesOptimizer(index) ? 0 :
                new OptimizerLayout(optimizerProjection, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            RecurrentCellStep cellStep => region.SharesCellStep(index) ? 0 :
                new RecurrentCellLayout(cellStep, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            AttentionResult trainingAttention => region.SharesAttentionResult(index) ? 0 :
                new AttentionResultLayout(trainingAttention, [.. step.Inputs.Select(s => region.Values[s])]).Work,
            Attention when region.IsPairedAttention(index) => 0,
            Attention attention => AttentionLayout.Resolve(attention,
                step.Inputs.Select(id => region.Values[id]).ToArray()).Work(attention),
            MatrixPower power => checked(count * Math.Max(1L, 2 * left.Dimensions[^1] * power.Multiplications)),
            MatrixRoutine when region.SharesQuantizedCell(index) => count,
            MatrixRoutine routine => new MatrixLayout(routine, [.. step.Inputs.Select(i => region.Values[i])]).Work,
            AffineSimulation simulation => left.Bytes / 4L * (simulation.Backward ? 12 : 7),
            SparseIndexTransform => checked(count + step.Inputs.Sum(i => Elements(region.Values[i]))),
            QuantizationSearch bounds => region.SharesClipping(index) ? 0 : bounds.Work,
            PackedSequence => checked(count + step.Inputs.Sum(i => Elements(region.Values[i]))),
            RaggedBatch ragged => checked((ragged.Action == RaggedAction.Attention ? 7L : 1L) * count +
                step.Inputs.Sum(i => Elements(region.Values[i]))),
            SparseMatrix { Action: SparseAction.SolveSystem } system =>
                checked(SparseMatrixKernel.SolveLayout(system, region.Values[step.Inputs[1]]).Work + 2 * left.Dimensions[0]),
            SparseMatrix { IsExtremeAdjoint: true } =>
                checked(count + 3L * left.Dimensions[0] * region.Values[step.Inputs[2]].Dimensions[1] + 4L * Elements(region.Values[step.Inputs[1]])),
            SparseMatrix { Action: SparseAction.SparseProduct, Columns: var columns } =>
                checked(count + left.Dimensions[0] * (32 + 2L * columns) + region.Values[step.Inputs[1]].Dimensions[0]),
            SparseMatrix { Action: SparseAction.SparseAddProduct, Columns: var width } =>
                checked(count + left.Dimensions[0] + 2L * region.Values[step.Inputs[1]].Dimensions[0] * width),
            SparseMatrix { Action: SparseAction.HybridProduct, Columns: var features } =>
                checked(count + 2 * left.Dimensions[0] * features),
            SparseMatrix { Action: SparseAction.SampledProduct } =>
                checked(count + 2 * left.Dimensions[0] * region.Values[step.Inputs[1]].Dimensions[1]),
            SparseMatrix { ProducesRecords: true } =>
                checked(count + step.Inputs.Sum(i => Elements(region.Values[i]))),
            SparseMatrix { Action: SparseAction.NormOne or SparseAction.NormTwo } => checked(2 * left.Dimensions[0] + 1),
            SparseMatrix { Action: SparseAction.Dense or SparseAction.Sum } or SparseMatrix { IsField: true } =>
                checked(count + left.Dimensions[0]),
            SparseMatrix sp => checked(2 * count + 2 * region.Values[step.Inputs[sp.MatrixSlot]].Dimensions[0] *
                region.Values[step.Inputs[^1]].Dimensions[1]),
            MovingQuantization observer => left.Bytes / 4L * (observer.Projection < 2 ? 9 : 2) +
                (observer.PerRow ? left.Dimensions[0] : 1L) * 32,
            WindowedFourier windows => new WindowedLayout(windows, [.. step.Inputs.Select(i => region.Values[i])]).Work,
            FourierTransform transform => new FourierLayout(transform, left).Work,
            SpectralTransform spectrum => new SpectralLayout(spectrum, [.. step.Inputs.Select(i => region.Values[i])]).Work,
            CacheUpdate cache => new CacheLayout(cache, [.. step.Inputs.Select(i => region.Values[i])]).Work,
            TopDetection => 2 * Elements(region.Values[step.Inputs[1]]) + 8 * (count / 3),
            DeformableConvolution deformation => new DeformableLayout(deformation,
                [.. step.Inputs.Select(i => region.Values[i])]).Work,
            { Kind: OperationKind.Det } => checked(Elements(left) * left.Dimensions[^1]),
            { Kind: OperationKind.Where } when region.Values[step.Inputs[1]].Type == ScalarType.Bool => 4 * count,
            { Kind: OperationKind.GlobalAveragePool or OperationKind.GlobalMaxPool } => Elements(left),
            { Kind: OperationKind.Softmax or OperationKind.LogSoftmax } => 5 * count,
            { Kind: OperationKind.Mean or OperationKind.Sum or OperationKind.Max or OperationKind.Min } => count * step.Inputs.Length,
            _ => PointwiseCost.Of(step.Operation).Operations * count
        };
    }

    /// <summary>Both the static graph inspector and typed regions supply already validated layouts.</summary>
    public static long EstimateDense(PortableOperation op, TensorSpec left, TensorSpec right, TensorSpec result)
    {
        long count = Elements(result);
        return op switch
        {
            TransposedConvolution transpose => checked(2 * Elements(left) * FilterWidth(right) +
                (transpose.HasBias ? count : 0)),
            Convolution convolution => checked(count * (2 * FilterWidth(right) + (convolution.HasBias ? 1 : 0))),
            Gemm gemm => checked(count * (2 * left.Dimensions[gemm.TransposeLeft ? 0 : 1] + (gemm.HasBias ? 1 : 0))),
            { Kind: OperationKind.MatMul } => checked(2 * count * left.Dimensions[^1]),
            _ => throw new ArgumentException("Expected a dense product.", nameof(op))
        };
    }

    private static long ProductWork(AffineProduct product, TensorSpec left, long count, long addend)
    {
        long work = product.Outer ? count : 2 * count * left.Dimensions[^1];
        if (product.Kind == OperationKind.AddBatchSum)
            work = work * left.Dimensions[0] + count * (left.Dimensions[0] - 1);
        if (!product.HasAddend) return work;
        return work + count + (product.Alpha == 1 ? 0 : count) + (product.Beta is 0 or 1 ? 0 : addend);
    }

    private static long FilterWidth(TensorSpec filter) => Elements(filter) / filter.Dimensions[0];
    private static long Elements(TensorSpec tensor) => tensor.Type switch
    {
        ScalarType.Float32 or ScalarType.Int32 => tensor.Bytes / sizeof(float),
        ScalarType.Int64 or ScalarType.Complex64 or ScalarType.Float64 => tensor.Bytes / sizeof(long),
        _ => tensor.Bytes - tensor.ParameterBytes
    };
}
