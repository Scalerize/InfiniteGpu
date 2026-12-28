using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class OperatorCoverageTests
{
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    private static void VerifyStandalone(CalibrationProbe probe)
    {
        var (inputs, expected) = probe.Data(1);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(probe.Program, inputs, default, default);
        Assert.Equal(Processor.Cpu, result.ObservedTarget.Processor);
        var actual = Assert.Single(result.Tensors);
        Assert.Equal(expected.Length, actual.Length);
        if (probe.Program.Values[^1].Type != ScalarType.Float32 ||
            probe.Program.Steps[0].Operation is CtcAlignment { Port: CtcPort.LogAlpha }) Assert.Equal(expected, actual);
        else
        {
            var reference = MemoryMarshal.Cast<byte, float>(expected);
            var measured = MemoryMarshal.Cast<byte, float>(actual);
            for (int i = 0; i < reference.Length; ++i)
                Assert.InRange(MathF.Abs(measured[i] - reference[i]), 0, 5e-5f + 1e-4f * MathF.Abs(reference[i]));
        }
    }

    [Fact]
    public void ExecuteAllDeclaredOperationsOnCpu()
    {
        // The large, fixed-shape graph uses opset 24. Check kernels that require
        // an earlier import, variable outputs and C# kernels individually.
        var standalone = new HashSet<OperationKind>();
        foreach (var kind in ProbeKind.All().DistinctBy(k => k.Operation))
        {
            var probe = new CalibrationProbe(kind, 8);
            var operation = probe.Program.Steps[0].Operation;
            if (!probe.Program.HasVariableOutputs && InfiniteGPU.Formats.Onnx.RegionModel.CpuImportGroup(operation) != 21 &&
                operation is not (ProductGradient or ConvolutionGradient or GridAdjoint or RecurrentCellStep or RecurrentAdjoint or
                    OptimizerProjection or GradientScale or ConvolutionCombination) &&
                !ManagedCpu.RequiresManaged(operation)) continue;
            VerifyStandalone(probe);
            standalone.Add(kind.Operation);
        }
        Assert.All(Enum.GetValues<OperationKind>().Where(SpecialArithmetic.Supports), op => Assert.Contains(op, standalone));
        Assert.Contains(OperationKind.MaxRoiPool, standalone);
        Assert.Contains(OperationKind.RoiAlign, standalone);
        Assert.Contains(OperationKind.RandomSample, standalone);
        var ops = Enum.GetValues<OperationKind>().Except(standalone).ToArray();
        var graph = new List<RegionStep>();
        var inputs = new TensorSpec[] { new(ScalarType.Float32, [2, 2]), new(ScalarType.Bool, [2, 2]),
            new(ScalarType.Float32, [1, 1, 2, 2]), new(ScalarType.Float32, [1, 1, 1, 1]),
            new(ScalarType.Float32, [2]), new(ScalarType.Int64, [2, 1]), new(ScalarType.Float32, [1]),
            new(ScalarType.Float32, [2, 1]), new(ScalarType.Float32, [1, 2, 2]),
            new(ScalarType.Float32, []), new(ScalarType.UInt8, [2, 2]), new(ScalarType.Float32, [1, 2, 1]),
            new(ScalarType.UInt8, []), new(ScalarType.UInt8, [1, 1, 2, 2]), new(ScalarType.UInt8, [1, 1, 1, 1]),
            new(ScalarType.Int64, [2]), new(ScalarType.Float32, [1, 2, 3]), new(ScalarType.Float32, [1, 1, 1]),
            new(ScalarType.Float32, [1, 3, 1]), new(ScalarType.Float32, [1, 4, 1]), new(ScalarType.Float32, [3]),
            new(ScalarType.Float32, [3, 1]), new(ScalarType.Float32, [1, 1]), new(ScalarType.Bool, []), new(ScalarType.Int64, [1, 1, 1, 1]) };
        int imageInputs = inputs.Length;
        inputs = [.. inputs, new(ScalarType.Float32, [1, 4]), new(ScalarType.Float32, [1, 2, 2, 2])];
        inputs = [.. inputs, new(ScalarType.Float32, [1, 2, 4]), new(ScalarType.Float32, [1, 2, 2])];
        int offsets = inputs.Length;
        inputs = [.. inputs, new(ScalarType.Float32, [1, 1, 2])];
        foreach (var op in ops)
        {
            graph.Add(op switch
            {
                OperationKind.If => new(ControlProbe.Build(op, 2).Steps[0].Operation, [23, 4, 4]),
                OperationKind.Loop => new(ControlProbe.Build(op, 2).Steps[0].Operation, [4]),
                OperationKind.Scan => new(ControlProbe.Build(op, 2).Steps[0].Operation, [4, 0]),
                >= OperationKind.ThresholdGradient and <= OperationKind.TanhGeluGradient =>
                    new(new ActivationGradient(op), [0, 0]),
                OperationKind.EmbeddingBagGradient => new(new EmbeddingBagAdjoint(null), [0, 0, 15, 15, 15]),
                OperationKind.EmbeddingBag => new(new EmbeddingBag(false, 0), [0, 15, 15]),
                OperationKind.OrderStatistics => new(new OrderStatistic(-1, null, false, false, false), [0]),
                OperationKind.Quantile =>
                    new(new TensorQuantile(1, false, false, QuantileInterpolation.Linear), [0, 9]),
                OperationKind.MaxUnpool => new(new MaxUnpooling([2, 2]), [3, 24]),
                OperationKind.IndexedMaxPoolGradient => new(new IndexedPoolAdjoint(new IndexedPooling([1, 1], true)), [3, 2, 24]),
                OperationKind.CumulativeExtrema => new(new CumulativeExtremum(1, false), [0]),
                OperationKind.IndexedMaxPool => new(new IndexedPooling([1, 1], false), [2]),
                OperationKind.FractionalPool => new(new FractionalPooling([2, 2], [1, 1], false), [2, offsets]),
                OperationKind.ActivatedGemm => new(new ActivatedProduct(false), [0, 0, 4]),
                OperationKind.ColumnNorm => new(new ColumnNorm(0, 1, false, false), [0]),
                OperationKind.SliceRenorm => new(new SliceRenorm(1, 2), [0]),
                OperationKind.Vandermonde => new(new PowerBasis(3, false), [4]),
                OperationKind.CrossProduct => new(new DenseContraction(op), [20, 20]),
                OperationKind.KroneckerProduct => new(new DenseContraction(op), [0, 0]),
                OperationKind.MultiDot => new(new DenseContraction(op), [0, 0, 0]),
                OperationKind.BilinearProduct => new(new DenseContraction(op), [0, 0, 8, 6]),
                OperationKind.OuterProduct => new(new AffineProduct(op), [4, 4]),
                OperationKind.AddOuterProduct => new(new AffineProduct(op), [4, 4, 4]),
                OperationKind.AddMatrixVector => new(new AffineProduct(op), [0, 4, 4]),
                OperationKind.AddBatchProduct or OperationKind.AddBatchSum => new(new AffineProduct(op), [8, 8, 4]),
                OperationKind.Conv => new(new Convolution(2, 1, false, [], [], []), [2, 3]),
                OperationKind.ConvTranspose => new(new TransposedConvolution(2, 1, false, [], [], [], []), [2, 3]),
                OperationKind.DepthToSpace or OperationKind.SpaceToDepth or OperationKind.ChannelShuffle =>
                    new(new ChannelRearrangement(op, 1), [2]),
                OperationKind.Pad => new(new TensorPadding([1, 0, 0, 1], value: 1), [0]),
                OperationKind.SafeSoftmax => new(new MaskedNormalization(op, 1), [0]),
                OperationKind.MaskedSoftmax => new(new MaskedNormalization(op, 1), [0, 1]),
                OperationKind.MaskedSoftmaxGradient => new(new MaskedNormalization(op, 1), [0, 0, 1]),
                OperationKind.SoftmaxGradient or OperationKind.LogSoftmaxGradient => new(new AxisOperation(op, 1), [0, 0]),
                OperationKind.NegativeLogLikelihoodLoss or OperationKind.SoftmaxCrossEntropyLoss =>
                    new(new ClassIndexLoss(op, LossReduction.Mean), [0, 15]),
                OperationKind.NegativeLogLikelihoodGradient =>
                    new(new ClassIndexLoss(op, LossReduction.Mean), [9, 0, 15, 9]),
                OperationKind.PaddingGradient => new(new PaddingGradient(new([0, 0, 0, 1], BorderMode.Edge), 1), [0, 7]),
                OperationKind.ChunkConcat => new(new ChunkConcatenation(1, 2), [0, 0]),
                OperationKind.MeshGrid => new(new MeshCoordinate([2, 2], 0), [4]),
                OperationKind.CartesianProduct => new(new SequenceAssembly(op), [4, 4]),
                OperationKind.BlockDiagonal or OperationKind.FlattenDense => new(new SequenceAssembly(op), [0, 0]),
                OperationKind.Stack => new(new AxisOperation(op, 1), [0, 0]),
                OperationKind.Roll => new(new TensorRoll([1, -1], [0, -1]), [0]),
                OperationKind.Rot90 => new(new QuarterTurn(1, -2, -1), [0]),
                _ when SignalWindow.Supports(op) => new(new SignalWindow(op, 1, false), [0]),
                OperationKind.Constant => new(TensorLiteral.Floats([2], [-3f, 4f]), [0]),
                OperationKind.FiniteDifference => new(new FiniteDifference(1), [0]),
                OperationKind.Covariance or OperationKind.Correlation => new(new CovarianceMatrix(op), [imageInputs]),
                OperationKind.LinearSpace => new(new SampledAxis(op, 3), [9, 9]),
                OperationKind.LogSpace => new(new SampledAxis(op, 3, 2), [9, 9]),
                OperationKind.Range => new(new ArithmeticRange(-3f, 5f, 7f), [0]),
                OperationKind.ConstantOfShape => new(new DenseFill([2, 2], -.25f), [0]),
                OperationKind.EyeLike => new(new IdentityMatrix(), [0]),
                OperationKind.AxisRange => new(new AxisRange(-1), [0]),
                OperationKind.OneHot => new(new CategoryIndicator(2), [15]),
                OperationKind.AffineGrid => new(new AffineGrid([1, 1, 1, 1], false), [16]),
                OperationKind.GridSample => new(new GridSampling(4, GridInterpolation.Linear, GridPadding.Border, true), [2, 2]),
                OperationKind.DFT => new(SpectralTransform.Discrete(1), [11]),
                OperationKind.STFT => new(SpectralTransform.Framed(1, 2), [11]),
                OperationKind.MelWeightMatrix => new(new MelFilterBank(1, 4, 4, 0, 2), [9]),
                OperationKind.TensorScatter => new(new CacheUpdate(1, false), [0, 7]),
                OperationKind.NonMaxSuppression => new(new TopDetection(), [imageInputs + 2, imageInputs + 3]),
                OperationKind.DeformConv => new(new DeformableConvolution(new Convolution(2, 1, false, [], [], [])),
                    [2, 3, imageInputs + 1]),
                OperationKind.Im2Col => new(new ImageColumns(op, [2, 2], [2, 2], [1, 1], [0, 0]), [2]),
                OperationKind.Col2Im => new(new ImageColumns(op, [2, 2], [2, 2], [1, 1], [0, 0], [2, 2]),
                    [inputs.Length + (int)OperationKind.Im2Col]),
                OperationKind.SlidingWindow => new(new SlidingWindow(0, 2, 1), [4]),
                OperationKind.WindowGradient => new(new SlidingWindow(-1, 2, 1, [3]), [0]),
                OperationKind.Diagonal or OperationKind.Trace => new(new MatrixDiagonal(op), [0]),
                OperationKind.DiagonalEmbedding => new(new MatrixDiagonal(op), [4]),
                OperationKind.DiagonalScatter => new(new MatrixDiagonal(op), [0, 4]),
                OperationKind.TraceGradient => new(new MatrixDiagonal(op, matrixShape: [2, 2]),
                    [inputs.Length + (int)OperationKind.Trace]),
                OperationKind.InactiveDropout => new(new InactiveDropout(.375), [0]),
                OperationKind.PReluGradient or OperationKind.PReluSlopeGradient =>
                    new(new TensorOperation(op), [0, 0, 0]),
                OperationKind.Glu => new(new GatedLinearUnit(op, 1), [0]),
                OperationKind.GluGradient => new(new GatedLinearUnit(op, 1), [7, 0]),
                OperationKind.GluTangent => new(new GatedLinearUnit(op, 1), [7, 0, 0]),
                OperationKind.GluGradientTangent => new(new GatedLinearUnit(op, 1), [0, 7, 0, 7, 0]),
                OperationKind.RReluGradient => new(new ActivationGradient(op), [0, 0, 0]),
                OperationKind.AveragePoolGradient => new(new AveragePoolAdjoint(2), [3, 2]),
                OperationKind.GatherGradient => new(GatherAdjoint.Table(2, 2), [0, 15]),
                OperationKind.SearchSorted => new(new SortedInsertion(true), [15, 5]),
                OperationKind.IsIn => new(new SetMembership(), [15, 5]),
                OperationKind.LayerNormalizationGradient => new(new LayerNormAdjoint(1), [0, 0, 7, 7, 4, 4]),
                OperationKind.RMSNormalizationGradient => new(new LayerNormAdjoint(1, 0, true), [0, 0, 7, 4]),
                OperationKind.BatchNormalizationGradient => new(new BatchStatistics(true, 0, .125f), [0, 0, 4, 4, 4]),
                OperationKind.GroupNormalizationGradient => new(new GroupNormAdjoint(1), [8, 8, 22, 22, 4]),
                OperationKind.WeightNormalization => new(new WeightScaling(0), [0, 7]),
                OperationKind.WeightNormalizationGradient => new(new WeightScaling(0, reverse: true), [0, 0, 7, 7]),
                OperationKind.EuclideanDistance or OperationKind.PairwiseDistance or OperationKind.DistanceMatrix =>
                    new(new VectorMetric(op), [0, 0]),
                OperationKind.CosineSimilarity => new(new VectorMetric(op, epsilon: .5f), [7, 7]),
                OperationKind.CondensedDistance => new(new VectorMetric(op), [0]),
                OperationKind.CondensedDistanceGradient => new(new VectorMetric(op), [6, 0, 6]),
                OperationKind.DistanceMatrixGradient => new(new VectorMetric(op), [0, 0, 0, 0]),
                OperationKind.AttentionProjection => new(new PackedAttentionProjection(1, 2), [16, 20]),
                OperationKind.SelfAttention => new(new ProjectedSelfAttention(1, 1), [17, 17, 17, 21, 20, 22, 6]),
                OperationKind.PadSequence => new(new SequencePadding(value: 1), [4, 6]),
                OperationKind.SliceGradient => new(new SliceUpdate(new(2, [0], [2], [0], [1]), [2, 2], true), [0]),
                OperationKind.SliceScatter => new(new SliceUpdate(new(2, [0], [1], [0], [1], true), [2, 2], false), [0, 4]),
                OperationKind.TransformerEncoderLayer => new(new TransformerEncoder(1, 1, false, false, 1e-5f),
                    [17, 21, 20, 22, 6, 6, 6, 6, 6, 22, 6, 22, 6]),
                OperationKind.GatherElementsGradient => new(GatherAdjoint.Elements(0), [7, 7, 5]),
                OperationKind.ResizeGradient => new(new ResizeAdjoint(new NearestResize(4, [1, 1, 2, 2], true),
                    [1, 1, 1, 1]), [2]),
                OperationKind.Resize => new(new NearestResize(4, [1, 1, 2, 2], false), [2]),
                OperationKind.NumericMask => new(new NumericMask(OperationKind.Equal), [0, 0]),
                OperationKind.Gemm => new(new Gemm(false, true, false), [0, 0]),
                OperationKind.Det => new(new TensorOperation(op), [0]),
                OperationKind.MatrixPower => new(new MatrixPower(3), [0]),
                OperationKind.LayerNormalization or OperationKind.RMSNormalization =>
                    new(new Normalization(op, -1, 1e-5f, false), [0, 4]),
                OperationKind.BatchNormalization => new(new Normalization(op, 1, 1e-5f, true), [0, 4, 4, 4, 4]),
                OperationKind.GroupNormalization => new(new ChannelNormalization(op, 1, 1e-5f), [2, 6, 6]),
                OperationKind.InstanceNormalization => new(new ChannelNormalization(op, null, 1e-5f), [2, 6, 6]),
                OperationKind.Attention => new(new Attention(), [2, 2, 2]),
                OperationKind.ReverseSequence => new(new SequenceReversal(), [0, 15]),
                OperationKind.RNN => new(new RecurrentLayer(op, 1), [17, 17, 17]),
                OperationKind.GRU => new(new RecurrentLayer(op, 1), [17, 18, 18]),
                OperationKind.LSTM => new(new RecurrentLayer(op, 1), [17, 19, 19]),
                OperationKind.RotaryEmbedding => new(new RotaryEmbedding(), [2, 11, 11]),
                OperationKind.BitwiseNot => new(new BitTransform(op), [10]),
                OperationKind.BitwiseAnd or OperationKind.BitwiseOr or OperationKind.BitwiseXor or OperationKind.BitShift =>
                    new(new BitTransform(op), [10, 10]),
                OperationKind.MatMulInteger => new(new QuantizedProduct(op, leftZero: false, rightZero: false), [10, 10]),
                OperationKind.QLinearMatMul => new(new QuantizedProduct(op), [10, 9, 12, 10, 9, 12, 9, 12]),
                OperationKind.ConvInteger => new(new QuantizedProduct(op, new Convolution(2, 1, false, [], [], []),
                    false, false), [13, 14]),
                OperationKind.QLinearConv => new(new QuantizedProduct(op, new Convolution(2, 1, false, [], [], [])),
                    [13, 9, 12, 14, 9, 12, 9, 12]),
                OperationKind.Shape or OperationKind.Size => new(new TensorExtent(op), [0]),
                OperationKind.Reshape => new(new ShapeTransform(op, [-1]), [0]),
                OperationKind.Squeeze => new(new ShapeTransform(op, []), [2]),
                OperationKind.Unsqueeze => new(new ShapeTransform(op, [0]), [0]),
                OperationKind.Expand => new(new ShapeTransform(op, [2, 2]), [4]),
                OperationKind.Gather or OperationKind.GatherElements => new(new GatherOperation(op, 1), [0, 5]),
                OperationKind.GatherND => new(new IndexedOperation(op), [0, 5]),
                OperationKind.ScatterND => new(new IndexedOperation(op), [0, 5, 0]),
                OperationKind.ScatterElements => new(new IndexedOperation(op, axis: 1), [0, 5, 7]),
                OperationKind.Slice => new(new SliceOperation(2, [-1], [long.MinValue], [1], [-1]), [0]),
                OperationKind.Gelu => new(new Gelu(), [0]),
                OperationKind.Swish => new(new Swish(), [0]),
                OperationKind.Clip => new(new Clip(false, false), [0]),
                OperationKind.Threshold => new(new ValueThreshold(1, -.5f), [0]),
                OperationKind.ReplaceNonFinite => new(new NonFiniteReplacement(), [0]),
                OperationKind.TensorClamp => new(new TensorOperation(op), [0, 0, 0]),
                OperationKind.CosineEmbeddingLoss => new(new SampleLoss(op, LossReduction.Mean), [0, 0, 4]),
                OperationKind.TripletMarginLoss => new(new SampleLoss(op, LossReduction.Mean, 1), [0, 0, 0]),
                OperationKind.MarginRankingLoss or OperationKind.SoftMarginGradient =>
                    new(new SampleLoss(op, LossReduction.None), [0, 0, 0]),
                _ when SampleLoss.Supports(op) => new(new SampleLoss(op, LossReduction.Mean), [0, 0]),
                >= OperationKind.AbsoluteLoss and <= OperationKind.SmoothL1Loss =>
                    new(new RegressionLoss(op, LossReduction.Mean), [0, 0]),
                >= OperationKind.SquaredLossGradient and <= OperationKind.SmoothL1LossGradient =>
                    new(new RegressionLoss(op, LossReduction.None), [0, 0, 0]),
                OperationKind.LRN => new(new LocalResponseNormalization(1, .25f, .5f), [2]),
                OperationKind.LpNormalization => new(new LpNormalization(), [0]),
                OperationKind.MeanVarianceNormalization => new(new MeanVarianceNormalization([0, 2, 3]), [2]),
                OperationKind.LpPool => new(new LpPooling([2, 2], [], [], []), [2]),
                OperationKind.GlobalLpPool => new(new GlobalLpPooling(), [2]),
                OperationKind.AveragePool or OperationKind.MaxPool => new(new Pooling(op, [2, 2], [], [], []), [2]),
                >= OperationKind.Elu and <= OperationKind.Shrink => new(new ActivationOperation(op), [0]),
                OperationKind.GlobalAveragePool or OperationKind.GlobalMaxPool => new(new TensorOperation(op), [2]),
                OperationKind.IsInf or OperationKind.IsFinite => new(new TensorOperation(op), [0]),
                OperationKind.Transpose => new(new Transpose([1, 0]), [0]),
                OperationKind.Concat => new(new AxisOperation(op, 0), [0, 0]),
                OperationKind.Flatten or OperationKind.LogSoftmax or OperationKind.Softmax =>
                    new(new AxisOperation(op, 1), [0]),
                OperationKind.Extrema => new(new ExtremumValue(false, 0, true), [0]),
                OperationKind.ArgMax or OperationKind.ArgMin => new(new IndexReduction(op, 0, true, preferNaN: true), [0]),
                OperationKind.ReduceAll or OperationKind.ReduceAny or OperationKind.NaNSum or OperationKind.NaNMean or
                    OperationKind.StandardDeviation or OperationKind.Variance => new(new StatisticalReduction(op, [0], false), [0]),
                OperationKind.Hardmax => new(new AxisOperation(op, -1), [0]),
                OperationKind.TopK => new(new RankedSelection(-1, 1), [0]),
                OperationKind.Cast => new(new TensorConversion(ScalarType.Float32), [0]),
                OperationKind.CastLike => new(new TensorConversion(), [0, 0]),
                OperationKind.Tile => new(new TensorTiling([2, 1]), [0]),
                OperationKind.CumSum => new(new CumulativeSum(1), [0]),
                OperationKind.CumProd => new(new CumulativeProduct(1), [0]),
                OperationKind.Trilu => new(new Triangle(true), [0]),
                OperationKind.DynamicQuantizeLinear => new(new DynamicQuantization(), [0]),
                OperationKind.QuantizeLinear => new(new LinearQuantization(true, false), [0, 9]),
                OperationKind.DequantizeLinear => new(new LinearQuantization(false, false), [10, 9]),
                OperationKind.FakeQuantize => new(new FakeQuantization(.25f, 3, -8, 7), [0]),
                OperationKind.FakeQuantizeGradient => new(new QuantizationGradient(), [0, 1]),
                OperationKind.Einsum => new(new EinsteinSum("ij,jk->ik"), [0, 0]),
                OperationKind.RepeatInterleave => new(new TensorTiling(2, -1), [0]),
                OperationKind.OrthogonalPolynomial => new(new OrthogonalPolynomial(PolynomialFamily.Legendre), [0, 0]),
                >= OperationKind.ReduceSum and <= OperationKind.ReduceSumSquare =>
                    new(new Reduction(op, [0], false), [0]),
                OperationKind.Not => new(new TensorOperation(op), [1]),
                OperationKind.And or OperationKind.Or or OperationKind.Xor => new(new TensorOperation(op), [1, 1]),
                OperationKind.Where => new(new TensorOperation(op), [1, 0, 0]),
                OperationKind.AddCMul or OperationKind.AddCDiv => new(new ScaledAddition(op), [0, 0, 0]),
                OperationKind.Lerp => new(new TensorOperation(op), [0, 0, 0]),
                OperationKind.Logit => new(new LogOdds(.25f), [0]),
                OperationKind.BesselK0 or OperationKind.BesselK1 or OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1 =>
                    new(new TensorOperation(op), [0]),
                OperationKind.BesselI0 or OperationKind.BesselI1 or OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1 =>
                    new(new TensorOperation(op), [0]),
                OperationKind.InverseErf or OperationKind.NormalQuantile or OperationKind.Entropy or OperationKind.LogSigmoidBuffer =>
                    new(new TensorOperation(op), [0]),
                OperationKind.Erfc or OperationKind.Erfcx or OperationKind.NormalCdf or OperationKind.LogNormalCdf =>
                    new(new TensorOperation(op), [0]),
                >= OperationKind.Deg2Rad and <= OperationKind.ExpM1 => new(new TensorOperation(op), [0]),
                <= OperationKind.IsNaN or >= OperationKind.Rsqrt and <= OperationKind.Frac =>
                    new(new TensorOperation(op), [0]),
                _ => new(new TensorOperation(op), [0, 0])
            });
        }
        // This synthetic region retains one output from every operation, including
        // all the unfused special-function temporaries charged by PointwiseCost.
        var region = new Region(inputs, graph, Enumerable.Range(inputs.Length, ops.Length).ToArray(), 64 * 1024);
        var values = Floats(1, 1, 1, 1);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region,
            [values, [1, 0, 1, 0], values, Floats(2), Floats(1, 1),
                MemoryMarshal.AsBytes(new long[] { 0, 1 }.AsSpan()).ToArray(), Floats(1), Floats(1, 1), values,
                Floats(1), [1, 1, 1, 1], Floats(1, 1), [0], [1, 1, 1, 1], [1],
                MemoryMarshal.AsBytes(new long[] { 0, 1 }.AsSpan()).ToArray(), Floats(1, 0, 1, 0, 1, 1),
                Floats(1), Floats(1, 1, 1), values, Floats(0, 0, 0), Floats(1, 1, 1), Floats(1), [1],
                BitConverter.GetBytes(0L), Floats(0, 0, 2, 2),
                new byte[8 * sizeof(float)], Floats(0, 0, 1, 1, 1, 1, 2, 2), Floats(.25f, .5f, 1, 0),
                Floats(.25f, .5f)], default, default);
        Assert.Equal(ops.Length, result.Tensors.Length);
        for (int i = 0; i < ops.Length; i++)
        {
            var op = ops[i];
            var bytes = result.Tensors[i];
            if (BitTransform.Supports(op))
            {
                byte value = op switch
                {
                    OperationKind.BitwiseNot => 254,
                    OperationKind.BitwiseXor => 0,
                    OperationKind.BitShift => 2,
                    _ => 1
                };
                Assert.Equal(new[] { value, value, value, value }, bytes);
                continue;
            }
            if (op is OperationKind.MatMulInteger or OperationKind.ConvInteger)
            {
                Assert.Equal(Enumerable.Repeat(op == OperationKind.MatMulInteger ? 2 : 1, 4).ToArray(),
                    MemoryMarshal.Cast<byte, int>(bytes).ToArray());
                continue;
            }
            if (op is OperationKind.QLinearMatMul or OperationKind.QLinearConv)
            {
                Assert.Equal(Enumerable.Repeat((byte)(op == OperationKind.QLinearMatMul ? 2 : 1), 4).ToArray(), bytes);
                continue;
            }
            if (op == OperationKind.RotaryEmbedding)
            {
                Assert.Equal(Floats(0, 2, 0, 2), bytes);
                continue;
            }
            if (op == OperationKind.DynamicQuantizeLinear)
            {
                Assert.Equal(new byte[] { 255, 255, 255, 255 }, bytes);
                continue;
            }
            if (op == OperationKind.QuantizeLinear)
            {
                Assert.Equal(new byte[] { 1, 1, 1, 1 }, bytes);
                continue;
            }
            if (op is OperationKind.Quantile or OperationKind.OrderStatistics)
            {
                Assert.Equal(Floats(1, 1), bytes);
                continue;
            }
            if (op is OperationKind.IndexedMaxPoolGradient or OperationKind.MaxUnpool)
            {
                Assert.Equal(Floats(2, 0, 0, 0), bytes);
                continue;
            }
            if (op == OperationKind.FakeQuantizeGradient)
            {
                Assert.Equal(Floats(1, 0, 1, 0), bytes);
                continue;
            }
            if (op == OperationKind.SearchSorted)
            {
                Assert.Equal(new long[] { 1, 2 }, MemoryMarshal.Cast<byte, long>(bytes).ToArray());
                continue;
            }
            if (op == OperationKind.IsIn)
            {
                Assert.Equal(new byte[] { 1, 1 }, bytes);
                continue;
            }
            if (op == OperationKind.WindowGradient)
            {
                Assert.Equal(Floats(1, 2, 1), bytes);
                continue;
            }
            if (op == OperationKind.DiagonalEmbedding || op == OperationKind.TraceGradient)
            {
                float d = op == OperationKind.TraceGradient ? 2 : 1;
                Assert.Equal(Floats(d, 0, 0, d), bytes);
                continue;
            }
            if (op == OperationKind.Trilu)
            {
                Assert.Equal(Floats(1, 1, 0, 1), bytes);
                continue;
            }
            if (op == OperationKind.MaskedSoftmax)
            {
                Assert.Equal(Floats(0, 1, 0, 1), bytes);
                continue;
            }
            if (op == OperationKind.NegativeLogLikelihoodGradient)
            {
                Assert.Equal(Floats(-1, 0, 0, -1), bytes);
                continue;
            }
            if (op == OperationKind.GluGradientTangent)
            {
                double slope = 1 / (1 + Math.Exp(1));
                var gradient = MemoryMarshal.Cast<byte, float>(bytes);
                Assert.Equal(4, gradient.Length);
                for (int j = 0; j < gradient.Length; ++j)
                    Assert.InRange(Math.Abs(gradient[j] - (j % 2 == 0 ? 1 : slope * (1 + slope))), 0, 1e-6);
                continue;
            }
            if (op == OperationKind.GluGradient)
            {
                double weight = 1 / (1 + Math.Exp(-1));
                var gradient = MemoryMarshal.Cast<byte, float>(bytes);
                Assert.Equal(4, gradient.Length);
                for (int j = 0; j < gradient.Length; ++j)
                    Assert.InRange(Math.Abs(gradient[j] - (j % 2 == 0 ? weight : weight * (1 - weight))), 0, 1e-6);
                continue;
            }
            if (op == OperationKind.BlockDiagonal)
            {
                Assert.Equal(Floats(1, 1, 0, 0, 1, 1, 0, 0, 0, 0, 1, 1, 0, 0, 1, 1), bytes);
                continue;
            }
            if (op == OperationKind.CumSum)
            {
                Assert.Equal(Floats(1, 2, 1, 2), bytes);
                continue;
            }
            if (op is OperationKind.ArgMin or OperationKind.ArgMax)
            {
                Assert.Equal(new long[] { 0, 0 }, MemoryMarshal.Cast<byte, long>(bytes).ToArray());
                continue;
            }
            if (op == OperationKind.Hardmax)
            {
                Assert.Equal(Floats(1, 0, 1, 0), bytes);
                continue;
            }
            if (op is OperationKind.LinearSpace or OperationKind.LogSpace)
            {
                float expected = op == OperationKind.LinearSpace ? 1 : 2;
                Assert.Equal(Floats(expected, expected, expected), bytes);
                continue;
            }
            if (op == OperationKind.NonMaxSuppression)
            {
                Assert.Equal(new long[] { 0, 0, 1, 0, 1, 0 }, MemoryMarshal.Cast<byte, long>(bytes).ToArray());
                continue;
            }
            if (op == OperationKind.MelWeightMatrix)
            {
                Assert.Equal(Floats(1, 0, 0), bytes);
                continue;
            }
            if (op is OperationKind.DFT or OperationKind.STFT)
            {
                SpatialNormTests.Compare(op.ToString(), Floats(2, 0, 0, 0), bytes);
                continue;
            }
            if (SignalWindow.Supports(op))
            {
                Assert.Equal(Floats(1), bytes);
                continue;
            }
            if (op is OperationKind.Constant or OperationKind.Range)
            {
                Assert.Equal(Floats(-3f, 4f), bytes);
                continue;
            }
            if (op is OperationKind.AxisRange or OperationKind.OneHot)
            {
                long[] expected = op == OperationKind.AxisRange ? [0, 1] : [1, 0, 0, 1];
                Assert.Equal(expected, MemoryMarshal.Cast<byte, long>(bytes).ToArray());
                continue;
            }
            if (op is OperationKind.EyeLike or OperationKind.ConstantOfShape)
            {
                Assert.Equal(op == OperationKind.EyeLike ? Floats(1, 0, 0, 1) : Floats(-.25f, -.25f, -.25f, -.25f), bytes);
                continue;
            }
            if (op is OperationKind.Shape or OperationKind.Size)
            {
                long[] expected = op == OperationKind.Size ? [4] : [2, 2];
                Assert.Equal(expected, MemoryMarshal.Cast<byte, long>(bytes).ToArray());
                continue;
            }
            if (region.Values[inputs.Length + i].Type == ScalarType.Bool)
            {
                byte[] expected = op switch
                {
                    OperationKind.And or OperationKind.Or => [1, 0, 1, 0],
                    OperationKind.ReduceAll or OperationKind.ReduceAny => [1, 1],
                    OperationKind.Not => [0, 1, 0, 1],
                    OperationKind.Equal or OperationKind.GreaterOrEqual or OperationKind.LessOrEqual => [1, 1, 1, 1],
                    OperationKind.IsFinite => [1, 1, 1, 1],
                    OperationKind.NotEqual => [0, 0, 0, 0],
                    OperationKind.IsNaN or OperationKind.IsInf or OperationKind.Greater or OperationKind.Less or OperationKind.Xor => [0, 0, 0, 0],
                    _ => throw new InvalidOperationException(op.ToString())
                };
                Assert.Equal(expected, bytes);
                continue;
            }
            double expectedValue = op switch
            {
                OperationKind.If => -1,
                OperationKind.Loop => 4,
                OperationKind.Scan => 3,
                OperationKind.Elu or OperationKind.Celu or OperationKind.LeakyRelu or OperationKind.Shrink or
                OperationKind.GlobalAveragePool or OperationKind.GlobalMaxPool or OperationKind.PRelu or OperationKind.Mean => 1,
                OperationKind.HardSigmoid => 0.7, OperationKind.HardSwish => 2.0 / 3,
                OperationKind.Selu => 1.0507010221481323, OperationKind.Softsign => 0.5,
                OperationKind.ThresholdedRelu or OperationKind.Mod => 0, OperationKind.Sum => 2,
                OperationKind.Mish => Math.Tanh(Math.Log(1 + Math.E)),
                OperationKind.Gemm => 2,
                OperationKind.Det => 0,
                OperationKind.MatrixPower => 4,
                OperationKind.Threshold => -.5,
                OperationKind.AddRelu => 2,
                OperationKind.ReplaceNonFinite or OperationKind.TensorClamp => 1,
                OperationKind.BinaryLogitsLoss or OperationKind.SoftMarginLoss => Math.Log(1 + Math.Exp(-1)),
                OperationKind.SoftMarginGradient => -1 / (1 + Math.E),
                OperationKind.HingeEmbeddingLoss or OperationKind.PoissonLoss or OperationKind.TripletMarginLoss => 1,
                OperationKind.MarginRankingLoss or OperationKind.CosineEmbeddingLoss => 0,
                OperationKind.KullbackLeiblerLoss => -1,
                >= OperationKind.AbsoluteLoss and <= OperationKind.SmoothL1LossGradient => 0,
                OperationKind.CumulativeExtrema => 1,
                OperationKind.IndexedMaxPool => 1,
                OperationKind.FractionalPool => 1,
                OperationKind.ActivatedGemm => 3,
                OperationKind.ColumnNorm => 2,
                OperationKind.SliceRenorm or OperationKind.Vandermonde => 1,
                OperationKind.CrossProduct => 0,
                OperationKind.KroneckerProduct => 1,
                OperationKind.MultiDot => 4,
                OperationKind.BilinearProduct => 5,
                OperationKind.OuterProduct => 1,
                OperationKind.AddOuterProduct => 2,
                OperationKind.AddMatrixVector or OperationKind.AddBatchProduct or OperationKind.AddBatchSum => 3,
                OperationKind.LRN => 1 / Math.Sqrt(1.25),
                OperationKind.LpNormalization => 1 / Math.Sqrt(2),
                OperationKind.MeanVarianceNormalization => 0,
                OperationKind.LpPool or OperationKind.GlobalLpPool => 2,
                OperationKind.LayerNormalization => 0,
                OperationKind.RMSNormalization => 1 / Math.Sqrt(1 + 1e-5),
                OperationKind.GroupNormalization or OperationKind.InstanceNormalization or
                    OperationKind.BatchNormalization or OperationKind.Attention or OperationKind.Reshape or
                    OperationKind.Squeeze or OperationKind.Unsqueeze or OperationKind.Expand or
                    OperationKind.Gather or OperationKind.GatherElements or OperationKind.Slice or OperationKind.ExpandLike => 1,
                OperationKind.GatherND or OperationKind.ScatterND or OperationKind.ScatterElements => 1,
                OperationKind.Gelu => .841344746,
                OperationKind.DepthToSpace or OperationKind.SpaceToDepth or OperationKind.ChannelShuffle => 1,
                OperationKind.Pad => 1,
                OperationKind.PaddingGradient => 2,
                OperationKind.NegativeLogLikelihoodLoss => -1,
                OperationKind.SoftmaxCrossEntropyLoss => Math.Log(2),
                OperationKind.Im2Col or OperationKind.Col2Im => 1,
                OperationKind.AffineGrid or OperationKind.GridSample => 1,
                OperationKind.TensorScatter => 1,
                OperationKind.DeformConv => 2,
                OperationKind.RNN => Math.Tanh(1),
                OperationKind.GRU => Math.Tanh(1) / (1 + Math.E),
                OperationKind.LSTM => Math.Tanh(Math.Tanh(1) / (1 + Math.Exp(-1))) / (1 + Math.Exp(-1)),
                OperationKind.LayerNormalizationGradient or OperationKind.RMSNormalizationGradient => 0,
                OperationKind.BatchNormalizationGradient => 0,
                OperationKind.GroupNormalizationGradient => 0,
                OperationKind.WeightNormalization => 1 / Math.Sqrt(2),
                OperationKind.WeightNormalizationGradient => -1,
                OperationKind.EuclideanDistance or OperationKind.PairwiseDistance or OperationKind.DistanceMatrix or
                    OperationKind.CondensedDistance or OperationKind.DistanceMatrixGradient or
                    OperationKind.CondensedDistanceGradient => 0,
                OperationKind.CosineSimilarity => 1,
                OperationKind.AttentionProjection => 1,
                OperationKind.SelfAttention => 2,
                OperationKind.PadSequence or OperationKind.ReverseSequence => 1,
                OperationKind.SliceGradient or OperationKind.SliceScatter => 1,
                OperationKind.TransformerEncoderLayer => 1,
                OperationKind.SlidingWindow => 1,
                OperationKind.Diagonal or OperationKind.DiagonalScatter => 1,
                OperationKind.Trace => 2,
                OperationKind.Extrema or OperationKind.InactiveDropout => 1,
                OperationKind.DequantizeLinear or OperationKind.FakeQuantize => 1,
                OperationKind.Glu => 1 / (1 + Math.Exp(-1)),
                OperationKind.GluTangent or OperationKind.RReluGradient => 1,
                OperationKind.AveragePoolGradient => .5,
                OperationKind.GatherGradient or OperationKind.GatherElementsGradient => 1,
                OperationKind.FiniteDifference => 0,
                OperationKind.Covariance => 4d / 3,
                OperationKind.Correlation => 1,
                OperationKind.ResizeGradient => 4,
                OperationKind.Resize => 1,
                OperationKind.NumericMask => 1,
                OperationKind.OrthogonalPolynomial => 1,
                OperationKind.NaNSum => 2, OperationKind.NaNMean => 1,
                OperationKind.Variance or OperationKind.StandardDeviation => 0,
                OperationKind.LogAddExp => 1 + Math.Log(2),
                OperationKind.LogAddExp2 => 2,
                OperationKind.Hypot => Math.Sqrt(2),
                OperationKind.Heaviside or OperationKind.FMin or OperationKind.FMax => 1,
                OperationKind.Remainder => 0,
                OperationKind.FloorDivide or OperationKind.TruncateDivide => 1,
                OperationKind.Swish => 1 / (1 + Math.Exp(-1)),
                OperationKind.ThresholdGradient or OperationKind.LeakyReluGradient or OperationKind.ShrinkGradient or
                    OperationKind.EluGradient or OperationKind.EluResultGradient => 1,
                OperationKind.HardTanhGradient or OperationKind.SigmoidGradient or OperationKind.TanhGradient => 0,
                OperationKind.HardSigmoidGradient => 1d / 6,
                OperationKind.HardSwishGradient => 5d / 6,
                OperationKind.SwishGradient => 0.9276705118714867,
                OperationKind.SoftplusGradient => 1 / (1 + Math.Exp(-1)),
                OperationKind.MishGradient => 1.0490362200997922,
                OperationKind.GeluGradient => 1.0833154705876864,
                OperationKind.TanhGeluGradient => 1.0829640838457826,
                OperationKind.Clip or OperationKind.AveragePool or OperationKind.MaxPool => 1,
                OperationKind.Abs or OperationKind.Ceil or OperationKind.Floor or OperationKind.Identity or
                OperationKind.Cast or OperationKind.CastLike or
                OperationKind.Tile or OperationKind.RepeatInterleave or
                OperationKind.TopK or OperationKind.Reciprocal or OperationKind.Relu or OperationKind.Round or OperationKind.Sign or
                OperationKind.Sqrt or OperationKind.Mul or OperationKind.Div or OperationKind.Pow or OperationKind.Max or
                OperationKind.Min or OperationKind.Where or OperationKind.ReduceMax or OperationKind.ReduceMin or
                OperationKind.ReduceProd or OperationKind.ReduceMean or OperationKind.Flatten or OperationKind.Concat or
                OperationKind.ChunkConcat or
                OperationKind.MeshGrid or OperationKind.CartesianProduct or OperationKind.FlattenDense or
                OperationKind.Stack or OperationKind.Roll or OperationKind.Rot90 or
                OperationKind.Transpose or OperationKind.CumProd => 1,
                OperationKind.Rsqrt or OperationKind.Trunc or OperationKind.Lerp => 1,
                OperationKind.AddCMul or OperationKind.AddCDiv => 2,
                OperationKind.Deg2Rad => Math.PI / 180,
                OperationKind.Rad2Deg => 180 / Math.PI,
                OperationKind.LogSigmoid => -Math.Log(1 + Math.Exp(-1)),
                OperationKind.LogSigmoidBuffer => Math.Exp(-1),
                OperationKind.PReluGradient => 1,
                OperationKind.PReluSlopeGradient => 0,
                OperationKind.Logit => Math.Log(3),
                OperationKind.Sinc or OperationKind.XLogY => 0,
                OperationKind.Log1P or OperationKind.XLog1PY => Math.Log(2),
                OperationKind.ExpM1 => Math.E - 1,
                OperationKind.Log2 or OperationKind.Log10 or OperationKind.Frac => 0,
                OperationKind.Add or OperationKind.Conv or OperationKind.ConvTranspose or OperationKind.ReduceSum or OperationKind.ReduceL1 or
                OperationKind.ReduceSumSquare or OperationKind.MatMul or OperationKind.Einsum => 2,
                OperationKind.Acos or OperationKind.Acosh or OperationKind.Log or OperationKind.Sub => 0,
                OperationKind.Asin => Math.Asin(1), OperationKind.Asinh => Math.Asinh(1),
                OperationKind.Atan => Math.Atan(1), OperationKind.Atanh => double.PositiveInfinity,
                OperationKind.Cos => Math.Cos(1), OperationKind.Cosh => Math.Cosh(1),
                OperationKind.EmbeddingBagGradient => 2,
                OperationKind.EmbeddingBag => 1,
                OperationKind.BesselK0 => .4210244382407084,
                OperationKind.BesselK1 => .6019072301972347,
                OperationKind.ScaledBesselK0 => 1.144463079806895,
                OperationKind.ScaledBesselK1 => 1.6361534862632585,
                OperationKind.BesselI0 => 1.2660658777520083,
                OperationKind.BesselI1 => .565159103992485,
                OperationKind.ScaledBesselI0 => .4657596075936404,
                OperationKind.ScaledBesselI1 => .20791041534970845,
                OperationKind.InverseErf or OperationKind.NormalQuantile => double.PositiveInfinity,
                OperationKind.Entropy => 0,
                OperationKind.Erfc => .1572992070502851,
                OperationKind.Erfcx => .427583576155807,
                OperationKind.NormalCdf => .8413447460685429,
                OperationKind.LogNormalCdf => Math.Log(.8413447460685429),
                OperationKind.Erf => 0.8427007929497149, OperationKind.Exp => Math.E,
                OperationKind.Neg => -1, OperationKind.Sigmoid => 1 / (1 + Math.Exp(-1)),
                OperationKind.Sin => Math.Sin(1), OperationKind.Sinh => Math.Sinh(1),
                OperationKind.Softplus => Math.Log(1 + Math.E), OperationKind.Tan => Math.Tan(1),
                OperationKind.Tanh => Math.Tanh(1), OperationKind.ReduceL2 => Math.Sqrt(2),
                OperationKind.ReduceLogSum => Math.Log(2), OperationKind.ReduceLogSumExp => Math.Log(2) + 1,
                OperationKind.SafeSoftmax => .5, OperationKind.MaskedSoftmaxGradient => 0,
                OperationKind.SoftmaxGradient => -1, OperationKind.LogSoftmaxGradient => 1 - 2 * Math.E,
                OperationKind.Softmax => 0.5, OperationKind.LogSoftmax => -Math.Log(2),
                _ => throw new InvalidOperationException(op.ToString())
            };
            foreach (float actual in MemoryMarshal.Cast<byte, float>(bytes))
                Assert.True(expectedValue == actual || Math.Abs(expectedValue - actual) < 1e-5,
                    $"{op} expected {expectedValue}, got {actual}");
        }
    }

    [Fact]
    public void ActualFxSlotsAreReboundOnEachCall()
    {
        var fx = new FxRegionExecutor(new RegionRuntime([OrtRegionBackend.Cpu(1)]), default, 1024);
        var gate = new FxRegion(0, 1, [new(FxOp.Sum, 0), new(FxOp.Greater, 1, Scalar: 0)], [2]);
        var x = new FxTensor(FxElementType.Float32, [2], Floats(2, -1));
        var inverted = x with { Data = Floats(-2, 1) };
        Assert.Equal(new byte[] { 1 }, fx.Execute(gate, [x], default)[0].Data);
        Assert.Equal(new byte[] { 0 }, fx.Execute(gate, [inverted], default)[0].Data);
        var branch = new FxRegion(1, 1, [new(FxOp.Multiply, 0, Scalar: 3), new(FxOp.Square, 1),
            new(FxOp.Mean, 2)], [2, 3]);
        var result = fx.Execute(branch, [x], default);
        Assert.Equal(Floats(36, 9), result[0].Data);
        Assert.Equal(Floats(22.5f), result[1].Data);
        Assert.Empty(result[1].Shape);
    }
}
