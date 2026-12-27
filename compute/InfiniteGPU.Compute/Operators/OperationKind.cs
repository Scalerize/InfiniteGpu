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
    Softmax, LogSoftmax, Flatten, Concat, Transpose, Conv
}

/// <summary>Index of source spellings. The adapter still verifies overload, attributes and types.</summary>
public static class OperationNames
{
    private static readonly FrozenDictionary<string, OperationKind> Names =
        Enum.GetValues<OperationKind>().ToFrozenDictionary(k => k.ToString(), StringComparer.Ordinal);

    public static OperationKind? Onnx(string domain, string name) =>
        domain is "" or "ai.onnx" && Names.TryGetValue(name, out var op) ? op : null;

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
        "prod" => OperationKind.ReduceProd, "logsumexp" => OperationKind.ReduceLogSumExp,
        "softmax" or "_softmax" => OperationKind.Softmax,
        "log_softmax" or "_log_softmax" => OperationKind.LogSoftmax,
        "cat" or "concat" or "concatenate" => OperationKind.Concat,
        "permute" => OperationKind.Transpose,
        "conv1d" or "conv2d" or "conv3d" or "convolution" => OperationKind.Conv,
        _ => null
    };
}
