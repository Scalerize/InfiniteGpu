using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Runtime.QueryKind;

namespace InfiniteGPU.Runtime;

public static partial class ModelQueries
{
    public static QueryValue Evaluate(ModelQuery op, ReadOnlySpan<QueryValue> args,
        ScalarType defaultReal = ScalarType.Float32, ModelEnvironment environment = default)
    {
        var a = args.Length > 0 ? args[0] : default;
        var b = args.Length > 1 ? args[1] : default;
        switch (op)
        {
            // Enum class and canonical member tokens are local to this pair.
            // They are neither object addresses nor hashes of user objects.
            case ModelQuery.EnumEqual or ModelQuery.EnumNotEqual when
                args is [{ Kind: Integers, Integers: [0, 0] }, { Kind: Integers, Integers: [0 or 1, 0 or 1] }]:
                return QueryValue.Boolean((b.Integers[0] == 0 && b.Integers[1] == 0) == (op == ModelQuery.EnumEqual));
            case ModelQuery.CompletedFuture when args is [{ Kind: Scalar, Scalar.Type: ScalarType.Bool },
                { Kind: Scalar, Scalar.Type: ScalarType.Int64 }] && a.Scalar.Number == System.Numerics.Complex.One:
                return b;
            // The boxed ATen scripting operators have fixed values in a compiled graph.
            case ModelQuery.Scripting when args.IsEmpty: return QueryValue.Boolean(true);
            case ModelQuery.HasTorchFunction when args.IsEmpty: return QueryValue.Boolean(false);
            case ModelQuery.Is or ModelQuery.IsNot when args.Length == 2:
                return QueryValue.Boolean(Identical(a, b) == (op == ModelQuery.Is));
            case ModelQuery.Unwrap when args.Length == 1 && a.Kind == Scalar:
                return a;
            case ModelQuery.Hash when args is [{ Kind: None }]:
                // Other hashes can depend on the source ABI, tensor addresses or process state.
                return QueryValue.Integer(0);
            case ModelQuery.Assert when args is [{ Kind: Scalar }, { Kind: Text }]:
                ScalarGuard.Assert(a.Scalar.Number != System.Numerics.Complex.Zero);
                return default;
            case ModelQuery.Range or ModelQuery.SizeRange when args.Length == 3:
                ScalarGuard.Range(Integer(a), Bound(b), Bound(args[2]), op == ModelQuery.SizeRange);
                return default;
            case ModelQuery.ParseDevice when args is [{ Kind: Text, Text: { } description }]:
                return new(ModelDevice.Parse(description));
            case ModelQuery.IndexedDevice when args is [{ Kind: Text, Text: { } type }, _]:
                return new(ModelDevice.Indexed(type, Integer(b)));
            case ModelQuery.DeviceEqual or ModelQuery.DeviceNotEqual when args is [{ Kind: Device }, { Kind: Device }]:
                return QueryValue.Boolean((a.Device == b.Device) == (op == ModelQuery.DeviceEqual));
            case ModelQuery.CanCast when args is [{ Kind: DataType }, { Kind: DataType }]:
                return QueryValue.Boolean(NumericPromotion.CanCast(a.Operand.Type, b.Operand.Type));
            case ModelQuery.Promote when args is [{ Kind: DataType }, { Kind: DataType }]:
                return new(NumericPromotion.Promote(a.Operand.Type, b.Operand.Type));
            case ModelQuery.TensorScalar when args is [{ Kind: Tensor }, { Kind: Scalar }]:
            case ModelQuery.ScalarPair when args is [{ Kind: Scalar }, { Kind: Scalar }]:
            case ModelQuery.ScalarTensor when args is [{ Kind: Scalar }, { Kind: Tensor }]:
            case ModelQuery.TensorPair when args is [{ Kind: Tensor }, { Kind: Tensor }]:
                return new(NumericPromotion.Result(a.Operand, b.Operand, defaultReal));
            case ModelQuery.CtcListLengths or ModelQuery.CtcTensorLengths:
                return CtcEligibility(op, args);
            case ModelQuery.AttentionBackend:
                return AttentionBackend(args, environment);
            case var observation when ModelEnvironment.Dependency(observation) != EnvironmentRead.None:
                return environment.Read(observation, args);
            default: throw Unsupported();
        }
    }

    private static long? Bound(QueryValue value) => value.Kind == None ? null : Integer(value);
    private static long Integer(QueryValue value) => value is { Kind: Scalar, Scalar.Type: ScalarType.Int64 }
        ? value.Scalar.Integer : throw Unsupported();

    private static bool Identical(QueryValue a, QueryValue b)
    {
        if (a.Kind == None || b.Kind == None) return a.Kind == b.Kind;
        if (a.Kind != Scalar || b.Kind != Scalar || a.Scalar.Type != b.Scalar.Type) throw Unsupported();
        return a.Scalar.Type switch
        {
            ScalarType.Bool => a.Scalar.Boolean == b.Scalar.Boolean,
            ScalarType.Int64 => a.Scalar.Integer == b.Scalar.Integer,
            ScalarType.Float64 => a.Scalar.Real == b.Scalar.Real,
            ScalarType.Complex128 => a.Scalar.Number == b.Scalar.Number,
            _ => throw Unsupported()
        };
    }

    private static NotSupportedException Unsupported() => new("Invalid graph query operands.");
}
