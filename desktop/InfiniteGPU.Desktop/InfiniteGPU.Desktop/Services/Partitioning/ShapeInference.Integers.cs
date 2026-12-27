using System;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

// Small literal tensors only. Do not infer a predicate or allocation from a
// wrapped integer, from a rounded fmod or from the upper bound of a variable axis.
internal static partial class ShapeInference
{
    private static long[]? UnaryIntegers(string operation, TensorLayout input)
    {
        if (input.Dimensions.Length > 1 || input.Integers is not { } values) return null;
        if (operation == "Not" ? input.ElementType != 9 : input.ElementType is not (6 or 7)) return null;
        long minimum = input.ElementType == 6 ? int.MinValue : long.MinValue;
        var result = new long[values.Length];
        for (int i = 0; i < values.Length; ++i)
        {
            long x = values[i];
            if (x == minimum) return null;
            result[i] = operation switch { "Not" => x == 0 ? 1 : 0, "Neg" => -x, _ => Math.Abs(x) };
        }
        return result;
    }

    private static long[]? Arithmetic(NodeProto node, int type, long[]? l, long[]? r)
    {
        if (l == null || r == null || (l.Length != r.Length && l.Length != 1 && r.Length != 1)) return null;
        string operation = node.OpType;
        if (type == 9 ? operation is not ("And" or "Or" or "Xor" or "Equal") :
            type is not (6 or 7) || operation is not ("Add" or "Mul" or "Sub" or "Div" or "Mod"
                or "Min" or "Max" or "Equal" or "Less" or "Greater" or "LessOrEqual" or "GreaterOrEqual"))
            return null;
        if (operation == "Mod" && Int(node, "fmod", 0) != 0) return null;
        if (l.Length == 0 || r.Length == 0) return [];
        var result = new long[Math.Max(l.Length, r.Length)];
        for (int i = 0; i < result.Length; ++i)
        {
            long x = l[l.Length == 1 ? 0 : i], y = r[r.Length == 1 ? 0 : i];
            if (operation is "Div" or "Mod" && (y == 0 || y == -1 && x == (type == 6 ? int.MinValue : long.MinValue)))
                return null;
            long value = checked(operation switch
            {
                "Add" => x + y, "Sub" => x - y, "Mul" => x * y, "Div" => x / y,
                "Mod" => Modulus(x, y), "Min" => Math.Min(x, y), "Max" => Math.Max(x, y),
                "And" => x & y, "Or" => x | y, "Xor" => x ^ y,
                "Less" => x < y ? 1 : 0, "Greater" => x > y ? 1 : 0,
                "LessOrEqual" => x <= y ? 1 : 0, "GreaterOrEqual" => x >= y ? 1 : 0,
                "Equal" => x == y ? 1 : 0, _ => throw Invalid()
            });
            if (type == 6 && value is < int.MinValue or > int.MaxValue) return null;
            result[i] = value;
        }
        return result;
    }

    private static long Modulus(long x, long y)
    {
        long remainder = x % y;
        return remainder != 0 && (remainder < 0) != (y < 0) ? remainder + y : remainder;
    }

    private static long[]? Select(long[]? condition, long[]? yes, long[]? no)
    {
        if (condition == null || yes == null || no == null) return null;
        if (condition.Length == 0 || yes.Length == 0 || no.Length == 0) return [];
        int length = Math.Max(condition.Length, Math.Max(yes.Length, no.Length));
        if (length > TensorLayout.MaxRank || condition.Length != 1 && condition.Length != length ||
            yes.Length != 1 && yes.Length != length || no.Length != 1 && no.Length != length) return null;
        var result = new long[length];
        for (int i = 0; i < length; ++i)
        {
            long[] source = condition[condition.Length == 1 ? 0 : i] != 0 ? yes : no;
            result[i] = source[source.Length == 1 ? 0 : i];
        }
        return result;
    }
}
