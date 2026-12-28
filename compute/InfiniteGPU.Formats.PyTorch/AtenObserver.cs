using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Match only the pinned overloads with the same four mutable observers and
    // scalar arguments as the pure six-result kernel. No write is bound directly.
    public static bool IsPrivateObserver(LibrarySchema schema) => schema.WritesState &&
        schema is { Name: "fused_moving_avg_obs_fake_quant", Overload: "" } or
            { Name: "_fused_moving_avg_obs_fq_helper", Overload: "" or "out" };

    private static LibrarySchema? ObserverEquivalent(LibrarySchema schema)
    {
        if (!ReferenceEquals(schema, Resolve(schema.Name, schema.Overload)) ||
            Resolve("_fused_moving_avg_obs_fq_helper_functional", "") is not { WritesState: false } pure ||
            !SameArguments(pure, schema) || pure.Inputs.Length != 7 || pure.Outputs.Length != 6 ||
            schema.Inputs.Length != (schema.Overload == "out" ? 9 : 7) ||
            schema.Outputs.Length != (schema.Name == "fused_moving_avg_obs_fake_quant" ? 1 : 2))
            return null;
        for (int i = 0; i < 7; ++i)
        {
            var port = schema.Inputs[i];
            if (i < 3 ? port != pure.Inputs[i] :
                port.Alias is not { Write: true } || port with { Alias = null } != pure.Inputs[i]) return null;
        }
        if (schema.Overload == "out" && schema.Inputs is not
            [.., { Name: "out0", Out: true, Alias.Write: true }, { Name: "out1", Out: true, Alias.Write: true }])
            return null;
        return pure;
    }
}
