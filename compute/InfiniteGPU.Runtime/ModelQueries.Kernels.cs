using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public static partial class ModelQueries
{
    // These decisions describe the tensors seen by the source CPU interpreter.
    // The distributed scheduler remains free to choose a different execution provider.
    private static QueryValue CtcEligibility(ModelQuery operation, ReadOnlySpan<QueryValue> args)
    {
        if (args is not [{ Kind: QueryKind.Tensor }, { Kind: QueryKind.Tensor }, _, _,
            { Kind: QueryKind.Scalar, Scalar.Type: ScalarType.Int64 }]) throw Unsupported();
        var expected = operation == ModelQuery.CtcTensorLengths ? QueryKind.Tensor : QueryKind.Integers;
        if (args[2].Kind != expected || args[3].Kind != expected) throw Unsupported();
        // Both overloads require CUDA log probabilities. Source tensors are CPU-only,
        // even when an eligible remote accelerator will execute the resulting loss.
        return QueryValue.Boolean(false);
    }

    private static QueryValue AttentionBackend(ReadOnlySpan<QueryValue> args, ModelEnvironment environment)
    {
        const EnvironmentRead flags = EnvironmentRead.FlashAttention | EnvironmentRead.MathAttention;
        if (args.Length != 8 || (environment.Observed & flags) != flags ||
            args[0].Layout is not { } query || args[1].Layout is not { } key || args[2].Layout is not { } value ||
            args[3].Kind != QueryKind.None && args[3].Layout == null ||
            args[5] is not { Kind: QueryKind.Scalar, Scalar.Type: ScalarType.Bool } ||
            args[7] is not { Kind: QueryKind.Scalar, Scalar.Type: ScalarType.Bool }) throw Unsupported();
        static double Number(QueryValue operand) => operand switch
        {
            { Kind: QueryKind.Scalar, Scalar.Type: ScalarType.Int64 } => operand.Scalar.Integer,
            { Kind: QueryKind.Scalar, Scalar.Type: ScalarType.Float64 } => operand.Scalar.Real,
            _ => throw Unsupported()
        };
        double dropout = Number(args[4]);
        if (!double.IsFinite(dropout) || dropout is < 0 or > 1 ||
            args[6].Kind != QueryKind.None && !double.IsFinite(Number(args[6]))) throw Unsupported();

        bool flash = environment.Enabled.HasFlag(EnvironmentRead.FlashAttention);
        bool math = environment.Enabled.HasFlag(EnvironmentRead.MathAttention);
        if (flash && dropout == 0 && Eligible(query, key, value, args[3].Layout, args[7].Scalar.Boolean))
            return QueryValue.Integer(1);
        if (math) return QueryValue.Integer(0);
        throw Unsupported();
    }

    private static bool Eligible(TensorMetadata q, TensorMetadata k, TensorMetadata v, TensorMetadata? mask, bool grouped)
    {
        static bool Dense(TensorMetadata meta) =>
            !meta.IsCoo && !meta.Specification.VariableAxis.HasValue && meta.Strides is [.., 1];
        var type = q.Specification.Type;
        if (type is not (ScalarType.Float32 or ScalarType.Float16 or ScalarType.BFloat16 or ScalarType.Float64) ||
            type != k.Specification.Type || type != v.Specification.Type || !Dense(q) || !Dense(k) || !Dense(v) ||
            q.Specification.Dimensions is not [var batches, var heads, var queries, var width] ||
            k.Specification.Dimensions is not [var kb, var kh, var keys, var kw] ||
            v.Specification.Dimensions is not [var vb, var vh, var values, var vw] ||
            queries <= 0 || keys <= 0 || values != keys || batches != kb || batches != vb ||
            kh != vh || width != kw || width != vw || kh <= 0 || (grouped ? heads % kh != 0 : heads != kh))
            return false;
        if (mask == null) return true;
        if (mask.Status?.RequiresGradient is not { } gradient) throw Unsupported();
        if (gradient || !Dense(mask)) return false;
        var shape = mask.Specification.Dimensions;
        return shape.Length is 2 or 4 && (shape[^2] == 1 || shape[^2] == queries) &&
            (shape[^1] == 1 || shape[^1] == keys) && (shape.Length == 2 ||
                (shape[0] == 1 || shape[0] == batches) && (shape[1] == 1 || shape[1] == heads));
    }
}
