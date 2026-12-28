using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Runtime.LiteRT;

/// <summary>Lower a bounded region to a single LiteRT subgraph. No input values or model files are read.</summary>
internal static partial class LiteModel
{
    internal const long MaxTensorBytes = 64L << 20;

    // Necessary layout constraints only. Encoding and full device delegation still have to succeed.
    internal static bool SupportsLayout(TensorRegion region) =>
        !region.HasVariableOutputs && !region.HasRandomDraws &&
        region.Values.All(v => v.Dimensions.Length <= 4 && v.Type is ScalarType.Float32 or ScalarType.Bool);

    internal static byte[] Compile(TensorRegion region, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(region);
        ct.ThrowIfCancellationRequested();
        if (!SupportsLayout(region))
            throw new NotSupportedException("Expected static FP32 or boolean LiteRT tensors of rank four or less.");
        var writer = new LiteWriter(region.Values.Length, region.TensorBytes);
        for (int i = 0; i < region.Values.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            writer.Value(region.Values[i]);
        }
        for (int step = 0; step < region.Steps.Length; ++step)
        {
            ct.ThrowIfCancellationRequested();
            var instruction = region.Steps[step];
            int output = region.InputCount + step;
            if (instruction.Inputs.IsEmpty) throw Unsupported(instruction.Operation);
            WriteStep(writer, region, instruction, output);
        }
        ct.ThrowIfCancellationRequested();
        return writer.Finish(region.InputCount, region.Outputs.AsSpan());
    }

    private static void WriteStep(LiteWriter writer, TensorRegion region, RegionStep step, int output)
    {
        var op = step.Operation;
        var inputs = step.Inputs.AsSpan();
        var source = region.Values[inputs[0]];
        int rank = source.Dimensions.Length;
        var result = region.Values[output];
        int Axis(long value) => checked((int)(value < 0 ? value + rank : value));
        int[]? parameters = null;
        LiteBuiltin builtin;
        // LiteRT schema v3. The two independent wire numbers are BuiltinOperator and
        // BuiltinOptions. A scratch tensor must be covered by the region's workspace budget.
        switch (op)
        {
            case NumericMask mask:
                int predicate = writer.Value(new(ScalarType.Bool, region.Values[output].Dimensions.AsSpan()));
                writer.Operator(Comparison(mask.Predicate), inputs, predicate, null);
                writer.Operator(new(53, LiteOptions.Cast), [predicate], output, null);
                return;
            case Convolution window:
                WriteConvolution(writer, region, inputs, output, window);
                return;
            case TensorOperation { Kind: MatMul } or Gemm { }:
                WriteMatMul(writer, region, step, output);
                return;
            case ChannelRearrangement { Kind: ChannelShuffle } shuffle when source.Type == ScalarType.Float32:
                SwapChannelGroups(writer, source, inputs[0], shuffle.Factor, output);
                return;
            case Pooling or ChannelRearrangement or ResizeOperation:
                WriteSpatial(writer, region, step, output);
                return;
            case TensorPadding pad:
                WritePadding(writer, pad, source, inputs[0], output);
                return;
            case TensorTiling tile:
                WriteTile(writer, tile, source, result, inputs[0], output);
                return;
            case CumulativeSum { Wide: false } sum:
                writer.Operator(new(128, LiteOptions.Cumsum, Flag: sum.Exclusive, Right: sum.Reverse),
                    [inputs[0], writer.Index(Axis(sum.Axis))], output, null);
                return;
            case TensorOperation { Kind: Reciprocal }:
                writer.Operator(new(42, LiteOptions.Div), [writer.Scalar(1f), inputs[0]], output, null);
                return;
            case TensorOperation { Kind: IsNaN }:
                writer.Operator(new(72, LiteOptions.NotEqual), [inputs[0], inputs[0]], output, null);
                return;
            case Reduction reduction when rank > 0:
                WriteReduction(writer, reduction, source, result, inputs[0], output);
                return;
            case TensorOperation { Kind: GlobalAveragePool or GlobalMaxPool }:
                parameters = [.. Enumerable.Range(2, rank - 2)];
                builtin = new(op.Kind == GlobalAveragePool ? 40 : 82, LiteOptions.Reducer, Flag: true);
                break;
            case AxisOperation { Kind: Softmax or LogSoftmax } axis when rank > 0:
                WriteSoftmax(writer, axis, source, Axis(axis.Axis), inputs[0], output);
                return;
            case AxisOperation { Kind: Concat } concat:
                builtin = new(2, LiteOptions.Concat, Axis: Axis(concat.Axis));
                break;
            case Transpose permutation when rank > 0:
                builtin = new(39, LiteOptions.Transpose);
                parameters = [.. permutation.Permutation.Select(i => checked((int)i))];
                break;
            case TensorOperation { Kind: ExpandLike } when result.Dimensions.Length > 0:
                writer.Operator(new(130, LiteOptions.BroadcastTo, Version: 2), [inputs[1]], output, Dimensions(result));
                return;
            case ShapeTransform { Kind: Expand } when region.Values[output].Dimensions.Length > 0:
                builtin = new(130, LiteOptions.BroadcastTo, Version: 2);
                parameters = Dimensions(region.Values[output]);
                break;
            case ShapeTransform { Kind: OperationKind.Reshape or Squeeze or Unsqueeze }:
            case AxisOperation { Kind: Flatten }:
            case TensorOperation { Kind: Identity }:
                builtin = new(22, LiteOptions.Reshape, Shape: Dimensions(region.Values[output]));
                break;
            case TensorOperation { Kind: Mean or Sum or Max or Min }:
                WriteAggregate(writer, region, step, output);
                return;
            case ActivationOperation { Kind: LeakyRelu, Alpha: float alpha }:
                builtin = new(98, LiteOptions.LeakyRelu, Scalar: alpha);
                break;
            case ActivationOperation { Kind: Elu, Alpha: 1 }:
                builtin = new(111);
                break;
            case Gelu gelu:
                builtin = new(150, LiteOptions.Gelu, Flag: gelu.Approximate);
                break;
            case Clip { Minimum: true, Maximum: false }:
                builtin = new(55, LiteOptions.MaximumMinimum);
                break;
            case Clip { Minimum: false, Maximum: true }:
                builtin = new(57, LiteOptions.MaximumMinimum);
                break;
            case ActivationOperation { Kind: HardSwish }:
                builtin = new(117, LiteOptions.HardSwish);
                break;
            case ActivationOperation or Swish { } or SignedInfinity or Clip { } or ScaledAddition:
            case TensorOperation { Kind: Rsqrt or Log2 or Log10 or Trunc or Frac or Deg2Rad or Rad2Deg
                or AddRelu or IsInf or IsFinite or TruncateDivide or Lerp }:
                WritePointwise(writer, region, step, output);
                return;
            case TensorOperation:
                builtin = op.Kind switch
                {
                    Abs => new(101, LiteOptions.Abs), Ceil => new(104), Cos => new(108, LiteOptions.Cos),
                    Exp => new(47, LiteOptions.Exp), Floor => new(8), Log => new(73),
                    Neg => new(59, LiteOptions.Neg), Relu => new(19), Round => new(116), Sigmoid => new(14),
                    Sign => new(158, LiteOptions.Sign), Sin => new(66), Sqrt => new(75), Tanh => new(28),
                    PRelu => new(54),
                    Add => new(0, LiteOptions.Add), Sub => new(41, LiteOptions.Sub),
                    Mul => new(18, LiteOptions.Mul), Div => new(42, LiteOptions.Div),
                    Pow => new(78, LiteOptions.Pow),
                    >= Equal and <= LessOrEqual or NotEqual => Comparison(op.Kind),
                    Not => new(87, LiteOptions.LogicalNot), And => new(86, LiteOptions.LogicalAnd),
                    Or => new(84, LiteOptions.LogicalOr), Xor => new(72, LiteOptions.NotEqual),
                    Where => new(123, LiteOptions.SelectV2),
                    _ => throw Unsupported(op)
                };
                break;
            default:
                throw Unsupported(op);
        }
        writer.Operator(builtin, inputs, output, parameters);
    }

    private static LiteBuiltin Comparison(OperationKind op) => op switch
    {
        Equal => new(71, LiteOptions.Equal), NotEqual => new(72, LiteOptions.NotEqual),
        Greater => new(61, LiteOptions.Greater), GreaterOrEqual => new(62, LiteOptions.GreaterEqual),
        Less => new(58, LiteOptions.Less), LessOrEqual => new(63, LiteOptions.LessEqual),
        _ => throw new NotSupportedException("Expected a LiteRT comparison.")
    };

    private static int[] Dimensions(TensorSpec spec) => [.. spec.Dimensions.Select(n => checked((int)n))];
    private static NotSupportedException Unsupported(PortableOperation op) =>
        new($"LiteRT cannot lower this {op.Kind} operation without changing its semantics or layout.");
}
