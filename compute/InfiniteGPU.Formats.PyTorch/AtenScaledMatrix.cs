using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsPhysicalWeight(string name) =>
        name is "_mixed_dtypes_linear" or "_weight_int4pack_mm_with_scales_and_zeros";

    private static AtenBinding PhysicalWeight(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs, AtenArguments settings)
    {
        var op = schema.Name == "_mixed_dtypes_linear"
            ? new MatrixRoutine(settings.Get("activation") switch
            {
                null or AtenNone or AtenText { Value: "none" } => MatrixFunction.MixedProduct,
                AtenText { Value: "relu" } => MatrixFunction.MixedProductRelu,
                AtenText { Value: "silu" } => MatrixFunction.MixedProductSilu,
                _ => throw Unsupported()
            })
            : new MatrixRoutine(MatrixFunction.WeightInt4Split) { Split = checked((int)settings.Integer("qGroupSize")) };
        return new(op, Enumerable.Range(0, inputs.Count).ToArray(), [], RegionShapes.Infer(op, [.. inputs]));
    }

    public static bool IsScaledProduct(string name) =>
        name is "_scaled_mm" or "_scaled_grouped_mm" or "_scaled_mm_v2" or "_scaled_grouped_mm_v2";

    private static AtenBinding ScaledMatrix(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs, AtenArguments settings)
    {
        bool grouped = schema.Name is "_scaled_grouped_mm" or "_scaled_grouped_mm_v2";
        if (inputs.Count != 4 || settings.Flag("use_fast_accum") ||
            (grouped ? settings.Get("out_dtype") is not (null or AtenNone or AtenType { Value: ScalarType.BFloat16 })
                : settings.Get("out_dtype") is not AtenType { Value: ScalarType.Float32 })) throw Unsupported();
        // aten::blas::ScalingType and SwizzleType. No implicit interpretation
        // of a blockwise scale, a packed stride, or a second set of factors.
        if (schema.Name.EndsWith("_v2", StringComparison.Ordinal))
        {
            long recipe = grouped ? 1 : 0;
            if (settings.Axes("recipe_a") is not [var a] || a != recipe ||
                settings.Axes("recipe_b") is not [var b] || b != recipe ||
                settings.Axes("swizzle_a") is not ([] or [0]) ||
                settings.Axes("swizzle_b") is not ([] or [0]) ||
                settings.Axes("contraction_dim") is not []) throw Unsupported();
        }
        var op = new MatrixRoutine(grouped ? MatrixFunction.GroupedFloat8 : MatrixFunction.ScaledFloat8);
        return new(op, [0, 1, 2, 3], [], RegionShapes.Infer(op, [.. inputs]));
    }
}
