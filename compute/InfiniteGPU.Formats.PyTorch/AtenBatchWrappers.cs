using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsBatchWrapper(LibrarySchema schema) => schema.Name switch
    {
        "_native_batch_norm_legit" => schema.Overload is "" or "out",
        "_batch_norm_impl_index" or "_batch_norm_impl_index_backward" or "_batch_norm_with_update_functional" or
            "batch_norm_backward" => schema.Overload == "",
        "_batch_norm_with_update" or "_native_batch_norm_legit_no_training" or "_batch_norm_no_update" or
            "cudnn_batch_norm" or "miopen_batch_norm" or "cudnn_batch_norm_backward" or
            "miopen_batch_norm_backward" => schema.Overload is "" or "out",
        _ => false
    };

    // An eval call has no training statistics. Opaque workspace and implementation
    // IDs have no portable value. A graph may omit these ports, never export them.
    public static bool HiddenBatchPort(string name, int port) => name switch
    {
        "_batch_norm_impl_index" or "cudnn_batch_norm" or "_batch_norm_with_update" => port >= 3,
        "_batch_norm_with_update_functional" => port == 3,
        "_native_batch_norm_legit_no_training" or "_batch_norm_no_update" => port > 0,
        _ => false
    };

    public static bool BatchUsesRunningBuffers(string name) => name is "_native_batch_norm_legit" or
        "_batch_norm_with_update" or "_batch_norm_with_update_functional" or
        "_native_batch_norm_legit_no_training" or "_batch_norm_no_update";

    private static LibrarySchema? BatchTarget(LibrarySchema schema)
    {
        if (!IsBatchWrapper(schema) || !ReferenceEquals(Resolve(schema.Name, schema.Overload), schema)) return null;
        return schema.Name is "_native_batch_norm_legit" or "_batch_norm_with_update"
            ? Resolve("_native_batch_norm_legit_functional", "") : Resolve(schema.Name, "");
    }

    private static AtenBinding BatchWrapper(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int output)
    {
        if (HiddenBatchPort(schema.Name, output) || (uint)output >= schema.Outputs.Length) throw Unsupported();
        bool vendor = schema.Name.StartsWith("cudnn_", StringComparison.Ordinal) ||
            schema.Name.StartsWith("miopen_", StringComparison.Ordinal);
        float epsilon = FloatLiteral(args.Get(vendor ? "epsilon" : "eps"));
        if (epsilon < 0 || !float.IsFinite(epsilon)) throw Invalid();
        if (schema.Name.EndsWith("_backward", StringComparison.Ordinal))
        {
            if (inputs.Count != (schema.Name == "miopen_batch_norm_backward" ? 5 : 6) ||
                inputs.Count == 6 && inputs[5] is not { Type: ScalarType.UInt8, IsAffineQuantized: false, Dimensions.Length: 1 } ||
                !vendor && (args.Get("output_mask") is not AtenIntegers { Values: [1, 1, 1] } ||
                    !args.Flag(schema.Name == "batch_norm_backward" ? "update" : "train")) ||
                schema.Name == "_batch_norm_impl_index_backward" && args.Integer("impl_index") != 0)
                throw Unsupported();
            // The analytic gradient needs x, dy, scale, mean and inverse
            // standard deviation. It never interprets vendor workspaces.
            int[] order = schema.Name == "batch_norm_backward" ? [0, 1, 2, 3, 4] : [1, 0, 2, 3, 4];
            var op = new BatchStatistics(true, output, epsilon);
            return new(op, order, [], RegionShapes.Infer(op, [.. order.Select(i => inputs[i])]));
        }
        float momentum = FloatLiteral(args.Get(vendor ? "exponential_average_factor" : "momentum"));
        if (momentum is < 0 or > 1 || !float.IsFinite(momentum)) throw Invalid();
        if (schema.Name is "_batch_norm_no_update" or "_native_batch_norm_legit_no_training")
        {
            if (inputs.Count != 5) throw Unsupported();
            var frozen = new Normalization(OperationKind.BatchNormalization, 1, epsilon, true);
            return new(frozen, [0, 1, 2, 3, 4], [], RegionShapes.Infer(frozen, [.. inputs]));
        }
        bool update = schema.Name == "_batch_norm_with_update_functional";
        if (inputs.Count != (update ? 5 : 3) || !update && !args.Flag("training") ||
            schema.Name == "_batch_norm_impl_index" && args.Flag("cudnn_enabled")) throw Unsupported();
        int slot = output >= 4 ? output - 1 : output;
        var batch = update ? new BatchStatistics(false, slot, epsilon, momentum) :
            new BatchStatistics(false, slot, epsilon);
        return new(batch, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(batch, [.. inputs]));
    }
}
