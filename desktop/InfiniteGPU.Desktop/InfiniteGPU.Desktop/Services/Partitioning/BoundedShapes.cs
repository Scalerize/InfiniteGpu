using System;
using System.Linq;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    internal static bool ChangesValuesOnly(string operation) => operation is
        "Abs" or "Acos" or "Acosh" or "Asin" or "Asinh" or "Atan" or "Atanh" or "Ceil"
        or "Cos" or "Cosh" or "Exp" or "Floor" or "Log" or "Neg" or "Reciprocal" or "Round"
        or "Sign" or "Sin" or "Sinh" or "Sqrt" or "Tan" or "Tanh" or "Relu" or "Gelu" or "Erf"
        or "LeakyRelu" or "Elu" or "Selu" or "Sigmoid" or "HardSigmoid" or "HardSwish" or "Softmax"
        or "LogSoftmax" or "Softplus" or "Softsign" or "Clip" or "Not" or "Trilu" or "ScatterND"
        or "ScatterElements" or "InstanceNormalization" or "LRN";

    /// <summary>For these operators output lengths are monotone in input lengths.
    /// Apply the registered shape rule at both ends of the interval. A dimension
    /// that can change value is never substituted as a literal in a downstream shape.</summary>
    internal static ShapeCall? LowerEndpoint(in ShapeCall call)
    {
        if (call.Key.Domain.Length != 0) throw Unknown(call.Node);
        string name = call.Key.Name;

        if (name == "Squeeze" && Axes(call.Node, call.Inputs) == null)
            throw Unknown(call.Node); // Rank can change on an axis of length 1.
        if (!ChangesValuesOnly(name) && name is not
            ("Identity" or "Cast" or "CastLike" or "IsInf" or "IsNaN" or "Add" or "Sub" or "Mul" or "Div"
             or "Mod" or "Pow" or "And" or "Or" or "Xor" or "Equal" or "Greater" or "Less" or "GreaterOrEqual"
             or "LessOrEqual" or "Min" or "Max" or "Sum" or "Mean" or "Where" or "MatMul" or "MatMulInteger"
             or "Gemm" or "Transpose" or "Shape" or "Size" or "Gather" or "GatherND" or "GatherElements"
             or "Concat" or "Flatten" or "Reshape" or "Squeeze" or "Unsqueeze" or "Slice" or "Dropout"
             or "ReduceMean" or "ReduceSum" or "ReduceMax" or "ReduceMin" or "ReduceProd" or "ReduceL1"
             or "ReduceL2" or "ReduceLogSum" or "ReduceLogSumExp" or "ReduceSumSquare" or "ArgMax" or "ArgMin"
             or "BatchNormalization" or "QuantizeLinear" or "DequantizeLinear" or "PRelu" or "CumSum" or "CumProd" or "BitCast" or
             "Celu" or "Mish" or "Hardmax" or "BitwiseAnd" or "BitwiseNot" or "BitwiseOr" or "BitwiseXor"))
            throw Unknown(call.Node);
        // An inferred dimension divided by copied extents would be indeterminate at zero.
        if (name == "Reshape" && call.Input(1).Integers is { } shape && shape.Contains(-1L) && shape.Contains(0L))
            throw Unknown(call.Node);
        var lower = (TensorLayout?[])call.Inputs.Clone();
        for (int i = 0; i < lower.Length; i++)
            if (lower[i] is { Minimum: { } dims } input) lower[i] = new(input.ElementType, dims);
        return new ShapeCall(call.Key, call.Node, lower);
    }

    internal static TensorLayout Interval(ShapeBinding binding, in ShapeCall upperCall, in ShapeCall lowerCall, int index)
    {
        // Declared shapes cannot be used to fill in missing data-dependent sizes.
        var upper = binding.Output(upperCall, index, null);
        var lower = binding.Output(lowerCall, index, null);
        if (upper.ElementType != lower.ElementType || upper.Dimensions.Length != lower.Dimensions.Length)
            throw Unknown(upperCall.Node);
        var high = upper.Dimensions;
        var low = lower.Dimensions;
        if (upperCall.Key.Name == "Slice")
        {
            // Negative indices can give a longer result on a shorter input. A slice cannot
            // grow the source axis. Use its entire interval for each affected variable axis.
            var source = upperCall.Input(0);
            for (int i = 0; i < high.Length; i++)
                if (source.IsVariable(i))
                {
                    low[i] = 0;
                    high[i] = source.Dimensions[i];
                }
        }
        // A Shape slice excluding all variable axes still carries known dimensions.
        if (upperCall.Key.Name == "Shape" && upper.Integers is { } shape &&
            lower.Integers is { } other && shape.AsSpan().SequenceEqual(other))
            return upper;
        return new TensorLayout(upper.ElementType, high).WithMinimum(low);
    }
}
