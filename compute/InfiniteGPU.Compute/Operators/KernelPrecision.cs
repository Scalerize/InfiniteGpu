namespace InfiniteGPU.Compute.Operators;

/// <summary>Compute precision for one homogeneous type variable, independent of placement and weight encoding.</summary>
public sealed class KernelPrecision(IRuntimeKernels kernels)
{
    public ScalarType ComputeType(LibrarySchema schema, string variable, ScalarType supplied)
    {
        if (schema is not { Dialect: "onnx", Domain: "", Since: > 0, Deprecated: false, WritesState: false } ||
            !schema.Types.TryGetValue(variable, out var types)) return supplied;
        var (operand, target, type) = supplied == ScalarType.BFloat16 && Numeric(schema.Name)
            ? ("bfloat16", "float", ScalarType.Float32)
            : IntegerType(schema.Name, variable, supplied);
        if (type == supplied || !types.Contains($"tensor({operand})") || !types.Contains($"tensor({target})"))
            return supplied;
        // Keep the declared kernel when available. Resolve the schema before checking the runtime.
        return !HasCpu(schema, variable, supplied) && HasCpu(schema, variable, type) ? type : supplied;
    }

    public static bool IntegerOperand(long type) => type is 2 or 3 or 4 or 5 or 12 or 13;

    public static bool IntegerKernel(string name) =>
        name is "Min" or "Max" or "Where" or "TopK" or "BitShift" or "Pow";

    // The operator schema must accept both types, even when only one precision
    // has a runtime implementation. Keep the condition of Where in bool.
    private static (string Input, string Output, ScalarType Type) IntegerType(
        string name, string variable, ScalarType supplied)
    {
        bool exponent = name == "Pow" && variable == "T1";
        bool select = name is "Where" or "TopK" && variable == "T";
        bool order = select || name is "Min" or "Max";
        return supplied switch
        {
            ScalarType.UInt8 when select || exponent => ("uint8", "int32", ScalarType.Int32),
            ScalarType.Int8 when select || exponent => ("int8", "int32", ScalarType.Int32),
            ScalarType.Int16 when order || exponent => ("int16", "int32", ScalarType.Int32),
            ScalarType.UInt16 when name is "Min" or "Max" or "BitShift" => ("uint16", "uint32", ScalarType.UInt32),
            ScalarType.UInt16 when select || exponent => ("uint16", "int32", ScalarType.Int32),
            ScalarType.UInt32 when select || exponent => ("uint32", "int64", ScalarType.Int64),
            // Where only copies bits. The two fixed-width integer casts are inverses.
            ScalarType.UInt64 when name == "Where" && select => ("uint64", "int64", ScalarType.Int64),
            _ => ("", "", supplied)
        };
    }

    public bool HasCpu(LibrarySchema schema, string variable, ScalarType type)
    {
        if (schema.Dialect != "onnx" || schema.Since is not > 0) return false;
        var key = new OperatorKey(schema.Domain, schema.Name, schema.Since.Value);
        return (kernels.Providers(key, variable, type) & KernelProviders.Cpu) != 0;
    }

    // Only numeric computations can widen. Storage, reinterpretation, random/stateful
    // calls, control flow and unknown operators are never rewritten by this rule.
    private static bool Numeric(string name) => name is
        "Abs" or "Acos" or "Acosh" or "Add" or "ArgMax" or "ArgMin" or "Asin" or "Asinh" or "Atan" or "Atanh" or
        "AveragePool" or "Ceil" or "Clip" or "Conv" or "ConvTranspose" or "Cos" or "Cosh" or "CumProd" or
        "CumSum" or "DFT" or "Det" or "Div" or "Elu" or "Equal" or "Erf" or "Exp" or "Floor" or "Gelu" or
        "Gemm" or "GlobalAveragePool" or "GlobalLpPool" or "GlobalMaxPool" or "Greater" or "GreaterOrEqual" or
        "GroupNormalization" or "HardSigmoid" or "HardSwish" or "Hardmax" or "InstanceNormalization" or
        "IsInf" or "IsNaN" or "LRN" or "LayerNormalization" or "LeakyRelu" or "Less" or "LessOrEqual" or
        "Log" or "LogSoftmax" or "LpNormalization" or "LpPool" or "MatMul" or "Max" or "MaxPool" or "Mean" or
        "MeanVarianceNormalization" or "Min" or "Mish" or "Mod" or "Mul" or "Neg" or "PRelu" or "Pow" or
        "RMSNormalization" or "Reciprocal" or "ReduceL1" or "ReduceL2" or "ReduceLogSum" or "ReduceLogSumExp" or
        "ReduceMax" or "ReduceMean" or "ReduceMin" or "ReduceProd" or "ReduceSum" or "ReduceSumSquare" or
        "Relu" or "RotaryEmbedding" or "Round" or "STFT" or "Sigmoid" or "Sign" or "Sin" or "Sinh" or "Softmax" or
        "Softplus" or "Softsign" or "Sqrt" or "Sub" or "Sum" or "Swish" or "Tan" or "Tanh" or "ThresholdedRelu" or
        "TopK" or "Where";
}
