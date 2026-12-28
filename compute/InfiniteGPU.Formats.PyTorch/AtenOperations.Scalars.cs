using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Do not infer this table by matching a tensor operation's short name.
    // In particular, int_to_int has different semantics from pow.int.
    private static readonly FrozenDictionary<(string Name, string Overload), ScalarFunction> Scalars = ScalarTable();

    public static IEnumerable<(string Name, string Overload)> ScalarSignatures => Scalars.Keys;

    public static string? AdapterName(LibrarySchema schema) =>
        PositionalSchema(schema) is { } positional ? AdapterName(positional) :
        ControlKind(schema) is { } control ? "Control_" + control :
        FileCommand(schema) is { } file ? "Control_" + file :
        DualKind(schema) is { } dual ? "Structure_" + dual :
        GradientKind(schema) is { } gradient ? "Gradient_" + gradient :
        ScalarKind(schema) is { } scalar ? "Scalar_" + scalar :
        DiagnosticKind(schema) is { } diagnostic ? "Control_" + diagnostic :
        QueryKindOf(schema) is { } query ? "Query_" + query :
        TextKind(schema) is { } text ? "Text_" + text :
        CollectionOperation(schema) is { } collection ? "Collection_" + collection :
            PropertyKind(schema) is { } property ? "Property_" + property : Kind(schema)?.ToString();

    public static ScalarFunction? ScalarKind(LibrarySchema schema)
    {
        if (schema is not { Dialect: "aten", Domain: "aten", Since: null, Deprecated: false,
                WritesState: false, Inputs.Length: 0, Attributes.Length: >= 1 and <= 3, Outputs.Length: 1 or 2 } ||
            !Scalars.TryGetValue((schema.Name, schema.Overload), out var function) ||
            !ReferenceEquals(schema, Resolve(schema.Name, schema.Overload))) return null;
        for (int i = 0; i < schema.Attributes.Length; i++)
            if (schema.Attributes[i] is not { Required: true, HasDefault: false, List: false,
                    KeywordOnly: false, Nullable: false } input || input.Position != i || !Numeric(input.Type)) return null;
        foreach (var output in schema.Outputs)
            if (output.Alias != null || output.List || output.Nullable || !Numeric(output.Type)) return null;
        return function;

        static bool Numeric(string type) => type is "int" or "bool" or "float" or "complex" or "number";
    }

    public static ScalarCall BindScalar(LibrarySchema schema, ReadOnlySpan<ScalarValue> values)
    {
        if (ScalarKind(schema) is not { } operation || values.Length != schema.Attributes.Length)
            throw new NotSupportedException("Expected a complete scalar overload.");
        for (int i = 0; i < values.Length; i++)
        {
            bool valid = schema.Attributes[i].Type switch
            {
                "int" => values[i].Type == ScalarType.Int64,
                "float" => values[i].Type == ScalarType.Float64,
                "complex" => values[i].Type == ScalarType.Complex128,
                "bool" => values[i].Type == ScalarType.Bool,
                // Dynamic Scalar overloads are qualified on real numbers. Integer and
                // complex calls require an independently typed overload.
                "number" => values[i].Type == ScalarType.Float64,
                _ => false
            };
            if (!valid) throw new NotSupportedException("Scalar argument type disagrees with the ATen overload.");
        }
        // The generic ATen unary overload converts the result to the C++ schema type.
        // Its typed siblings return the original double or int64 directly.
        if (schema.Overload == "Scalar" && schema.Outputs[0].Type == "number")
            return new(operation, operation is ScalarFunction.Floor or ScalarFunction.Ceiling
                ? ScalarType.Int32 : ScalarType.Float32);
        return new(operation);
    }

    private static FrozenDictionary<(string, string), ScalarFunction> ScalarTable()
    {
        var table = new Dictionary<(string, string), ScalarFunction>();
        Add("Bool", ScalarFunction.Boolean, "float", "int");
        Add("Complex", ScalarFunction.Complex, "Scalar", "bool_bool", "bool_float", "bool_int", "float_bool",
            "float_float", "float_int", "int_bool", "int_float", "int_int");
        Add("Float", ScalarFunction.Real, "Scalar", "bool", "int");
        Add("Int", ScalarFunction.Integer, "Scalar", "bool", "float");
        Add("__and__", ScalarFunction.And, "bool", "int");
        Add("__derive_index", ScalarFunction.Index, "");
        Add("__lshift__", ScalarFunction.LeftShift, "int");
        Add("__not__", ScalarFunction.Not, "");
        Add("__or__", ScalarFunction.Or, "bool", "int");
        Add("__range_length", ScalarFunction.RangeLength, "");
        Add("__round_to_zero_floordiv", ScalarFunction.TruncateDivision, "int");
        Add("__rshift__", ScalarFunction.RightShift, "int");
        Add("__xor__", ScalarFunction.Xor, "bool", "int");
        Add("acos", ScalarFunction.Acos, "Scalar", "complex", "float", "int");
        Add("acosh", ScalarFunction.Acosh, "Scalar", "complex", "float", "int");
        Add("add", ScalarFunction.Add, "", "complex", "complex_float", "complex_int", "float", "float_complex",
            "float_int", "int", "int_complex", "int_float");
        Add("angle", ScalarFunction.Angle, "Scalar", "complex", "float", "int");
        Add("asin", ScalarFunction.Asin, "Scalar", "complex", "float", "int");
        Add("asinh", ScalarFunction.Asinh, "Scalar", "complex", "float", "int");
        Add("atan", ScalarFunction.Atan, "Scalar", "complex", "float", "int");
        Add("atan2", ScalarFunction.Atan2, "Scalar_Scalar", "float", "float_int", "int", "int_float");
        Add("atanh", ScalarFunction.Atanh, "Scalar", "complex", "float", "int");
        Add("ceil", ScalarFunction.Ceiling, "Scalar", "float", "int");
        Add("copysign", ScalarFunction.CopySign, "", "float", "float_int", "int", "int_float");
        Add("cos", ScalarFunction.Cos, "Scalar", "complex", "float", "int");
        Add("cosh", ScalarFunction.Cosh, "Scalar", "complex", "float", "int");
        Add("degrees", ScalarFunction.Degrees, "Scalar", "float", "int");
        Add("div", ScalarFunction.Divide, "", "complex", "float", "int");
        Add("divmod", ScalarFunction.DivideRemainder, "float", "float_int", "int", "int_float");
        Add("eq", ScalarFunction.Equal, "", "bool", "complex", "complex_float", "float", "float_complex",
            "float_int", "int", "int_float");
        Add("erf", ScalarFunction.Erf, "Scalar", "float", "int");
        Add("erfc", ScalarFunction.Erfc, "Scalar", "float", "int");
        Add("gamma", ScalarFunction.Gamma, "Scalar", "float", "int");
        Add("lgamma", ScalarFunction.LogGamma, "Scalar", "float", "int");
        Add("exp", ScalarFunction.Exp, "Scalar", "complex", "float", "int");
        Add("expm1", ScalarFunction.ExpM1, "Scalar", "float", "int");
        Add("fabs", ScalarFunction.Absolute, "Scalar", "float", "int");
        Add("factorial", ScalarFunction.Factorial, "int");
        Add("floor", ScalarFunction.Floor, "Scalar", "float", "int");
        Add("floordiv", ScalarFunction.FloorDivide, "", "float", "float_int", "int", "int_float");
        Add("fmod", ScalarFunction.Modulus, "", "float", "float_int", "int", "int_float");
        Add("frexp", ScalarFunction.SplitExponent, "");
        Add("gcd", ScalarFunction.Gcd, "int");
        Add("ge", ScalarFunction.GreaterOrEqual, "", "float", "float_int", "int", "int_float");
        Add("gt", ScalarFunction.Greater, "", "float", "float_int", "int", "int_float");
        Add("isfinite", ScalarFunction.IsFinite, "complex", "float");
        Add("isinf", ScalarFunction.IsInfinity, "complex", "float");
        Add("isnan", ScalarFunction.IsNaN, "complex", "float");
        Add("ldexp", ScalarFunction.Scale, "");
        Add("le", ScalarFunction.LessOrEqual, "", "float", "float_int", "int", "int_float");
        Add("log", ScalarFunction.Log, "Scalar", "complex", "float", "int");
        Add("log", ScalarFunction.LogBase, "Scalar_Scalar", "complex_complex", "complex_float", "complex_int",
            "float_complex", "float_float", "float_int", "int_complex", "int_float", "int_int");
        Add("log10", ScalarFunction.Log10, "Scalar", "complex", "float", "int");
        Add("log1p", ScalarFunction.LogP1, "Scalar", "float", "int");
        Add("lt", ScalarFunction.Less, "", "float", "float_int", "int", "int_float");
        Add("mathremainder", ScalarFunction.IeeeRemainder, "", "float", "float_int", "int", "int_float");
        Add("modf", ScalarFunction.SplitFraction, "");
        Add("mul", ScalarFunction.Multiply, "", "complex", "complex_float", "complex_int", "float",
            "float_complex", "float_int", "int", "int_complex", "int_float");
        Add("ne", ScalarFunction.NotEqual, "", "bool", "complex", "complex_float", "float", "float_complex",
            "float_int", "int", "int_float");
        Add("neg", ScalarFunction.Negate, "Scalar", "complex", "float", "int");
        Add("polar", ScalarFunction.Polar, "Scalar_Scalar", "float", "float_int", "int", "int_float");
        Add("pow", ScalarFunction.Power, "Scalar_Scalar", "complex", "complex_float", "float", "float_complex",
            "float_int", "int", "int_float");
        Add("pow", ScalarFunction.IntegerPower, "int_to_int");
        Add("radians", ScalarFunction.Radians, "Scalar", "float", "int");
        Add("remainder", ScalarFunction.Remainder, "", "float", "float_int", "int", "int_float");
        Add("round", ScalarFunction.Round, "Scalar", "float", "int");
        Add("sin", ScalarFunction.Sin, "Scalar", "complex", "float", "int");
        Add("sinh", ScalarFunction.Sinh, "Scalar", "complex", "float", "int");
        Add("sqrt", ScalarFunction.Sqrt, "Scalar", "complex", "float", "int");
        Add("sub", ScalarFunction.Subtract, "", "complex", "complex_float", "complex_int", "float",
            "float_complex", "float_int", "int", "int_complex", "int_float");
        Add("tan", ScalarFunction.Tan, "Scalar", "complex", "float", "int");
        Add("tanh", ScalarFunction.Tanh, "Scalar", "complex", "float", "int");
        return table.ToFrozenDictionary();

        void Add(string name, ScalarFunction function, params ReadOnlySpan<string> overloads)
        {
            foreach (string overload in overloads) table.Add((name, overload), function);
        }
    }
}
