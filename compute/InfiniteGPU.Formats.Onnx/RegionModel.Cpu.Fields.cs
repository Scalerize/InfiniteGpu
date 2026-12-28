using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>Version 1 of the built-in CPU domain. Encode finite options by their IEEE bit
/// patterns so the transport cannot round tolerances or lose a flag or a signed zero.</summary>
public static partial class RegionModel
{
    private static (string Opcode, long[] Fields) EncodeCpu(PortableOperation operation) => operation switch
    {
        SpecialArithmetic op => (op.Kind.ToString(), [op.Order, BitConverter.SingleToInt32Bits(op.RelativeTolerance),
            BitConverter.SingleToInt32Bits(op.AbsoluteTolerance), Flag(op.EqualNaN), BitConverter.SingleToInt32Bits(op.Epsilon)]),
        TensorSeries op => (op.Kind.ToString(), [op.Axis, op.Count, op.Fill, BitConverter.SingleToInt32Bits(op.Scale),
            Flag(op.Variant), .. op.Dimensions]),
        AffineSimulation op => (nameof(AffineSimulation), [op.Axis ?? -1, op.Minimum, op.Maximum,
            op.Projection, Flag(op.Learnable), Flag(op.Backward), Flag(op.EnabledInput),
            BitConverter.SingleToInt32Bits(op.GradFactor), Flag(op.Scale.HasValue),
            BitConverter.SingleToInt32Bits(op.Scale ?? 0), op.ZeroPoint]),
        CtcAlignment op => (nameof(CtcAlignment), [(int)op.Port, op.Blank, (int)op.Reduction, Flag(op.ZeroInfinity),
            .. op.InputLengths, .. op.TargetLengths]),
        ProbabilityLoss op => (nameof(ProbabilityLoss), [Flag(op.Gradient), (int)op.Reduction, Flag(op.Weighted)]),
        Histogram op => (nameof(Histogram), HistogramFields(op)),
        SegmentReduction op => (nameof(SegmentReduction), [(int)op.Method, op.Axis, Flag(op.Gradient),
            Flag(op.Initial.HasValue), BitConverter.SingleToInt32Bits(op.Initial.GetValueOrDefault())]),
        EmbeddingRenorm op => (nameof(EmbeddingRenorm), [BitConverter.DoubleToInt64Bits(op.MaxNorm)]),
        MarginObjective op => (nameof(MarginObjective), [op.Mask ? 2 : op.Gradient ? 1 : 0, (int)op.Reduction,
            Flag(op.Multiple), Flag(op.Weighted), Flag(op.Squared), BitConverter.SingleToInt32Bits(op.Margin)]),
        QuantizedTensorOperation op => (nameof(QuantizedTensorOperation), QuantizedFields(op)),
        QuantizationSearch op => (nameof(QuantizationSearch), [op.Elements, op.Bins,
            BitConverter.DoubleToInt64Bits(op.Ratio), op.Bits, Flag(op.Minimum)]),
        PackedSequence op => (nameof(PackedSequence), [(int)op.Action, op.Batch, op.Rows, op.Time, op.Steps,
            Flag(op.BatchFirst), BitConverter.SingleToInt32Bits(op.Padding)]),
        RaggedBatch op => (nameof(RaggedBatch), [(int)op.Action, op.Batch, op.Width, op.Capacity, op.Extent,
            BitConverter.SingleToInt32Bits(op.Padding), op.Index]),
        SparseMatrix op => (nameof(SparseMatrix), [(int)op.Storage, (int)op.Action, op.Rows, op.Columns,
            Flag(op.Coalesced), BitConverter.SingleToInt32Bits(op.Alpha), BitConverter.SingleToInt32Bits(op.Beta), Flag(op.InferSize),
            op.BlockRows, op.BlockColumns, op.SourceColumns]),
        SparseIndexTransform op => (nameof(SparseIndexTransform), [(int)op.Function, op.Extent,
            Flag(op.Int32), Flag(op.Transpose), BitConverter.SingleToInt32Bits(op.Padding)]),
        MovingQuantization op => (nameof(MovingQuantization), [BitConverter.SingleToInt32Bits(op.AveragingConstant),
            op.Minimum, op.Maximum, op.Axis, Flag(op.PerRow), Flag(op.Symmetric), op.Projection]),
        MatrixResultCopy => (nameof(MatrixResultCopy), []),
        DoubleArithmetic op => (nameof(DoubleArithmetic), [(int)op.Function, op.LiteralBits]),
        FloatDecomposition op => (nameof(FloatDecomposition), [Flag(op.Exponent), Flag(op.Ucrt)]),
        TensorRepeats op => (nameof(TensorRepeats), [op.OutputSize, Flag(op.Indices), op.Axis ?? long.MinValue]),
        CounterRandom op => (nameof(CounterRandom), [op.Seed, op.Offset]),
        SobolSequence op => (nameof(SobolSequence), [(int)op.Step,op.Dimension,op.Count,op.Generated]),
        SampleTransform op => (nameof(SampleTransform), [(int)op.Law, (int)op.Source, (int)op.Type,
            BitConverter.SingleToInt32Bits(op.First), BitConverter.SingleToInt32Bits(op.Second)]),
        TensorBitCast view => (nameof(TensorBitCast), [(int)view.Target]),
        MatrixRoutine op => ("Matrix_" + op.Function, [op.Projection, Flag(op.Upper), Flag(op.Right),
            Flag(op.Transpose), Flag(op.UnitDiagonal), Flag(op.CheckErrors), Flag(op.Full), Flag(op.Hermitian),
            Flag(op.AbsoluteInput), Flag(op.RelativeInput), op.Split, BitConverter.DoubleToInt64Bits(op.Norm),
            Flag(op.AbsoluteTolerance.HasValue), BitConverter.DoubleToInt64Bits(op.AbsoluteTolerance ?? 0),
            Flag(op.RelativeTolerance.HasValue), BitConverter.DoubleToInt64Bits(op.RelativeTolerance ?? 0)]),
        NuclearNorm op => (nameof(NuclearNorm), [op.Rows, op.Columns, Flag(op.KeepDimensions)]),
        WindowedFourier op => (nameof(WindowedFourier), [op.Length, op.Hop, op.Width, Flag(op.Window),
            Flag(op.Inverse), Flag(op.Center), Flag(op.Normalized), Flag(op.OneSided), op.OutputLength ?? 0]),
        FourierTransform op => (nameof(FourierTransform), [(int)op.Spectrum, (int)op.Scale, Flag(op.Inverse),
            op.Axes.Length, .. op.Axes.Select(i => (long)i), .. op.Lengths.Select(i => (long)i)]),
        _ => throw InvalidCpuProgram()
    };

    private static PortableOperation DecodeCpu(string name, long[] fields)
    {
        if (name == nameof(MatrixResultCopy) && fields.Length == 0) return new MatrixResultCopy();
        if (name == nameof(FloatDecomposition) && fields.Length == 2)
            return new FloatDecomposition(Flag(fields[0]), Flag(fields[1]));
        if (name == nameof(TensorRepeats) && fields.Length == 3)
            return new TensorRepeats(fields[0], Flag(fields[1]), fields[2] == long.MinValue ? null : fields[2]);
        if (name == nameof(DoubleArithmetic) && fields.Length == 2)
            return new DoubleArithmetic((DoubleFunction)Int(fields[0]), BitConverter.Int64BitsToDouble(fields[1]));
        if (name == nameof(CounterRandom) && fields.Length == 2)
            return new CounterRandom(fields[0], fields[1]);
        if (name == nameof(SobolSequence) && fields.Length == 4)
            return new SobolSequence((SobolStep)Int(fields[0]),Int(fields[1]),Int(fields[2]),Int(fields[3]));
        if (name == nameof(SampleTransform) && fields.Length == 5)
            return new SampleTransform((SampleLaw)Int(fields[0]), (SampleInputs)Int(fields[1]),
                (ScalarType)Int(fields[2]), BitConverter.Int32BitsToSingle(Int(fields[3])),
                BitConverter.Int32BitsToSingle(Int(fields[4])));
        if (name == nameof(TensorBitCast) && fields is [var type] && TensorBitCast.Supports((ScalarType)Int(type)))
            return new TensorBitCast((ScalarType)type);
        if (name == nameof(Histogram)) return ReadHistogram(fields);
        if (name == nameof(SegmentReduction) && fields.Length == 5 && (Flag(fields[3]) || fields[4] == 0))
            return new SegmentReduction((SegmentMethod)Int(fields[0]), Int(fields[1]),
                Flag(fields[3]) ? BitConverter.Int32BitsToSingle(Int(fields[4])) : null, Flag(fields[2]));
        if (name == nameof(EmbeddingRenorm) && fields.Length == 1)
            return new EmbeddingRenorm(BitConverter.Int64BitsToDouble(fields[0]));
        if (name == nameof(MarginObjective) && fields.Length == 6)
            return new MarginObjective(fields[0] switch
            {
                0 => OperationKind.MarginObjective,
                1 => OperationKind.MarginGradient,
                2 => OperationKind.MarginTargets,
                _ => throw InvalidCpuProgram()
            }, (LossReduction)Int(fields[1]), Flag(fields[2]), Flag(fields[3]), Flag(fields[4]),
                BitConverter.Int32BitsToSingle(Int(fields[5])));
        if (name == nameof(CtcAlignment) && fields.Length is >= 4 and <= 68 && fields.Length % 2 == 0)
        {
            int batchSize = (fields.Length - 4) / 2;
            return new CtcAlignment((CtcPort)Int(fields[0]), Int(fields[1]), (LossReduction)Int(fields[2]), Flag(fields[3]),
                fields.AsSpan(4, batchSize), fields.AsSpan(4 + batchSize));
        }
        if (name == nameof(ProbabilityLoss) && fields.Length == 3)
            return new ProbabilityLoss(Flag(fields[0]) ? OperationKind.BinaryProbabilityGradient :
                OperationKind.BinaryProbabilityLoss, (LossReduction)Int(fields[1]), Flag(fields[2]));
        if (name == nameof(QuantizedTensorOperation)) return ReadQuantized(fields);
        if (name == nameof(QuantizationSearch) && fields.Length == 5)
            return new QuantizationSearch(Int(fields[0]), Int(fields[1]), BitConverter.Int64BitsToDouble(fields[2]),
                Int(fields[3]), Flag(fields[4]));
        if (name == nameof(PackedSequence) && fields.Length == 7)
            return new PackedSequence((PackedAction)Int(fields[0]), Int(fields[1]), Int(fields[2]), Int(fields[3]),
                Int(fields[4]), Flag(fields[5]), BitConverter.Int32BitsToSingle(Int(fields[6])));
        if (name == nameof(RaggedBatch) && fields.Length == 7)
            return new RaggedBatch((RaggedAction)Int(fields[0]), Int(fields[1]), Int(fields[2]), Int(fields[3]),
                Int(fields[4]), BitConverter.Int32BitsToSingle(Int(fields[5])), Int(fields[6]));
        if (name == nameof(SparseMatrix) && fields.Length == 11)
            return new SparseMatrix((SparseStorage)Int(fields[0]), (SparseAction)Int(fields[1]),
                Int(fields[2]), Int(fields[3]), Flag(fields[4]),
                BitConverter.Int32BitsToSingle(Int(fields[5])), BitConverter.Int32BitsToSingle(Int(fields[6])), Flag(fields[7]),
                Int(fields[8]), Int(fields[9]), Int(fields[10]));
        if (name == nameof(SparseIndexTransform) && fields.Length == 5)
            return new SparseIndexTransform((SparseIndexFunction)Int(fields[0]), Int(fields[1]),
                Flag(fields[2]), Flag(fields[3]), BitConverter.Int32BitsToSingle(Int(fields[4])));
        if (name == nameof(MovingQuantization) && fields.Length == 7)
            return new MovingQuantization(BitConverter.Int32BitsToSingle(Int(fields[0])), Int(fields[1]),
                Int(fields[2]), Int(fields[3]), Flag(fields[4]), Flag(fields[5]), Int(fields[6]));
        if (name == nameof(AffineSimulation) && fields.Length == 11)
            return new AffineSimulation(fields[0] == -1 ? null : Int(fields[0]), Int(fields[1]), Int(fields[2]),
                Int(fields[3]), Flag(fields[4]), Flag(fields[5]), Flag(fields[6]),
                BitConverter.Int32BitsToSingle(Int(fields[7])),
                Flag(fields[8]) ? BitConverter.Int32BitsToSingle(Int(fields[9])) : null, Int(fields[10]));
        const string prefix = "Matrix_";
        if (name.StartsWith(prefix, StringComparison.Ordinal) && fields.Length == 16 &&
            Enum.TryParse<MatrixFunction>(name.AsSpan(prefix.Length), out var function))
        {
            double norm = BitConverter.Int64BitsToDouble(fields[11]);
            if (double.IsNaN(norm)) throw InvalidCpuProgram();
            return new MatrixRoutine(function, Int(fields[0]))
            {
                Upper = Flag(fields[1]), Right = Flag(fields[2]), Transpose = Flag(fields[3]),
                UnitDiagonal = Flag(fields[4]), CheckErrors = Flag(fields[5]), Full = Flag(fields[6]),
                Hermitian = Flag(fields[7]), AbsoluteInput = Flag(fields[8]), RelativeInput = Flag(fields[9]),
                Split = Int(fields[10]), Norm = norm,
                AbsoluteTolerance = Tolerance(fields[12], fields[13]),
                RelativeTolerance = Tolerance(fields[14], fields[15])
            };
        }
        if (name == nameof(NuclearNorm) && fields.Length == 3)
            return new NuclearNorm(fields[0], fields[1], Flag(fields[2]));
        if (name == nameof(WindowedFourier) && fields.Length == 9)
            return new WindowedFourier(Int(fields[0]), Int(fields[1]), Int(fields[2]), Flag(fields[3]),
                Flag(fields[4]), Flag(fields[5]), Flag(fields[6]), Flag(fields[7]), fields[8] == 0 ? null : Int(fields[8]));
        if (name == nameof(FourierTransform) && fields is [_, _, _, >= 1 and <= 32, ..] &&
            fields.Length == 4 + 2 * fields[3])
        {
            int rank = (int)fields[3];
            return new FourierTransform((Spectrum)Int(fields[0]), (FourierScale)Int(fields[1]), Flag(fields[2]),
                Array.ConvertAll(fields[4..(4 + rank)], Int), Array.ConvertAll(fields[(4 + rank)..], Int));
        }
        if (fields.Length is >= 5 and <= 37 && Enum.TryParse<OperationKind>(name, out var series) &&
            TensorSeries.Supports(series))
            return new TensorSeries(series, fields[0], fields[1], fields[2],
                BitConverter.Int32BitsToSingle(Int(fields[3])), Flag(fields[4]), fields.AsSpan(5));
        if (fields.Length == 5 && Enum.TryParse<OperationKind>(name, out var kind) && SpecialArithmetic.Supports(kind))
            return new SpecialArithmetic(kind, fields[0], BitConverter.Int32BitsToSingle(Int(fields[1])),
                BitConverter.Int32BitsToSingle(Int(fields[2])), Flag(fields[3]), BitConverter.Int32BitsToSingle(Int(fields[4])));
        throw InvalidCpuProgram();
    }

    private static double? Tolerance(long present, long bits)
    {
        if (!Flag(present)) return null;
        double value = BitConverter.Int64BitsToDouble(bits);
        if (!double.IsFinite(value)) throw InvalidCpuProgram();
        return value;
    }

    private static int Int(long value) => value is >= int.MinValue and <= int.MaxValue ? (int)value : throw InvalidCpuProgram();
    private static long Flag(bool value) => value ? 1 : 0;
    private static bool Flag(long value) => value switch { 0 => false, 1 => true, _ => throw InvalidCpuProgram() };
}
