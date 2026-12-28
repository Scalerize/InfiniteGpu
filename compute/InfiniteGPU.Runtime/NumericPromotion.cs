using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Type inference for scalar values, rank-zero tensors and higher-rank tensors.
/// Querying a dtype never materializes a tensor or grants a provider that storage type.</summary>
public static class NumericPromotion
{
    private static int Category(ScalarType type) => type switch
    {
        ScalarType.Bool => 0,
        ScalarType.UInt8 or ScalarType.Int8 or ScalarType.Int16 or ScalarType.Int32 or ScalarType.Int64 => 1,
        ScalarType.Float16 or ScalarType.BFloat16 or ScalarType.Float32 or ScalarType.Float64 => 2,
        ScalarType.Complex64 or ScalarType.Complex128 => 3,
        _ => throw Unsupported()
    };

    // Narrowing within a numeric category is permitted by can_cast. That does not imply
    // that an individual value is representable, or that a transfer is lossless.
    public static bool CanCast(ScalarType source, ScalarType target) => Category(source) <= Category(target);

    public static ScalarType Promote(ScalarType left, ScalarType right)
    {
        int a = Category(left), b = Category(right);
        if (left == right) return left;
        if (a < b) (left, right, a, b) = (right, left, b, a);
        if (a == 3)
            return left == ScalarType.Complex128 || right is ScalarType.Complex128 or ScalarType.Float64
                ? ScalarType.Complex128 : ScalarType.Complex64;
        if (a != b) return left;
        if (a == 2)
            return left == ScalarType.Float64 || right == ScalarType.Float64 ? ScalarType.Float64 : ScalarType.Float32;
        // The narrowest signed integer covering both signed and unsigned bytes is Int16.
        if (left == ScalarType.Int64 || right == ScalarType.Int64) return ScalarType.Int64;
        if (left == ScalarType.Int32 || right == ScalarType.Int32) return ScalarType.Int32;
        return ScalarType.Int16;
    }

    public static ScalarType Result(TypeOperand left, TypeOperand right, ScalarType defaultReal)
    {
        if (defaultReal is not (ScalarType.Float32 or ScalarType.Float64)) throw Unsupported();
        var a = Resolve(left, defaultReal);
        var b = Resolve(right, defaultReal);
        if (left.Source == right.Source) return Promote(a, b);
        if (left.Source < right.Source) (a, b) = (b, a);
        int higher = Category(a), lower = Category(b);
        if (higher == 3) return a;
        if (lower == 3) return higher == 2 ? Complex(a) : b;
        if (higher == 2) return a;
        return higher == 0 || lower == 2 ? Promote(a, b) : a;
    }

    private static ScalarType Resolve(TypeOperand value, ScalarType defaultReal)
    {
        int category = Category(value.Type);
        return value.Source switch
        {
            TypeSource.Tensor or TypeSource.RankZero => value.Type,
            TypeSource.Scalar when category == 2 => defaultReal,
            TypeSource.Scalar when category == 3 => Complex(defaultReal),
            TypeSource.Scalar when value.Type is ScalarType.Bool or ScalarType.Int64 => value.Type,
            _ => throw Unsupported()
        };
    }

    private static ScalarType Complex(ScalarType real) => real switch
    {
        ScalarType.BFloat16 or ScalarType.Float32 => ScalarType.Complex64,
        ScalarType.Float64 => ScalarType.Complex128,
        _ => throw Unsupported()
    };

    private static NotSupportedException Unsupported() => new("Unsupported numeric type combination.");
}

public enum TypeSource { Scalar, RankZero, Tensor }

public readonly record struct TypeOperand(ScalarType Type, TypeSource Source);
