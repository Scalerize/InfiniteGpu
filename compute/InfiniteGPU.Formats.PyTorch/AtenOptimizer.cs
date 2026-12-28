using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static OptimizerFamily FamilyOf(LibrarySchema schema) => schema.Name switch
    {
        "_fused_sgd" or "_fused_sgd_" => OptimizerFamily.Sgd,
        "_fused_adam" or "_fused_adam_" => OptimizerFamily.Adam,
        "_fused_adamw" or "_fused_adamw_" => OptimizerFamily.AdamW,
        "_fused_adagrad" or "_fused_adagrad_" => OptimizerFamily.Adagrad,
        _ => throw Unsupported()
    };

    public static bool IsOptimizer(LibrarySchema schema) => schema.Name is
        "_fused_sgd" or "_fused_sgd_" or "_fused_adam" or "_fused_adam_" or "_fused_adamw" or "_fused_adamw_" or
        "_fused_adagrad" or "_fused_adagrad_";

    public static bool HasTensorRate(LibrarySchema schema) => schema.Overload is "tensor_lr" or "tensor_lr_out";
    public static int OptimizerPorts(LibrarySchema schema) => OptimizerProjection.PortCount(FamilyOf(schema), HasTensorRate(schema));

    // Number of operands in one update lane. AMP is a distinct state transition.
    public static int OptimizerOperands(LibrarySchema schema) => schema.Inputs.Count(port => !port.Nullable);

    private static LibrarySchema? OptimizerPure(LibrarySchema schema)
    {
        if (!IsOptimizer(schema) || !ReferenceEquals(schema, Resolve(schema.Name, schema.Overload))) return null;
        var pure = Resolve(schema.Name.TrimEnd('_'), HasTensorRate(schema) ? "tensor_lr" : "");
        int ports = OptimizerPorts(schema);
        bool output = schema.Overload is "out" or "tensor_lr_out";
        bool writes = output || schema.Name.EndsWith('_');
        if (pure == null || pure.WritesState || pure.Outputs.Length != ports ||
            pure.Outputs.Any(p => !p.List || p.Type != "List[Tensor]") ||
            !schema.Attributes.SequenceEqual(pure.Attributes) || schema.WritesState != writes ||
            schema.Outputs.Length != (writes ? 0 : ports) || schema.Inputs.Length != pure.Inputs.Length + (output ? 1 : 0) ||
            output && schema.Inputs[^1] is not { Name: "out", Out: true, List: true, Alias.Write: true })
            return null;
        for (int i = 0; i < pure.Inputs.Length; ++i)
        {
            var a = schema.Inputs[i];
            var b = pure.Inputs[i];
            bool write = writes && i < ports && (!output || i != 0);
            if (a.Out || a.Type != b.Type || a.Name != b.Name || a.Position != b.Position || a.List != b.List ||
                a.Nullable != b.Nullable || (a.Alias?.Write == true) != write) return null;
        }
        return pure;
    }

    private static AtenBinding BindOptimizer(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int port)
    {
        if (inputs.Count != OptimizerOperands(schema) || schema.WritesState) throw Unsupported();
        var family = FamilyOf(schema);
        if (family is OptimizerFamily.Adam or OptimizerFamily.AdamW && !args.Flag("amsgrad"))
            throw Unsupported();
        float Number(string name) => (float)args.Number(name, 0);
        var op = new OptimizerProjection(family, port, HasTensorRate(schema), Number("lr"), Number("weight_decay"),
            Number("momentum"), Number("dampening"), Number("eps"), args.Flag("maximize"), args.Flag("is_first_step"),
            args.Flag("nesterov"), Number("beta1"), Number("beta2"), Number("lr_decay"));
        return new(op, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(op, [.. inputs]));
    }
}
