using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Commands are tied to the local, owning provider. They cannot be treated as
    // numerical CPU operators when the relevant driver is absent.
    private static readonly FrozenDictionary<(string Name, string Overload), AcceleratorResource> Resources =
        new Dictionary<(string, string), AcceleratorResource>
        {
            [("cuda", "")] = AcceleratorResource.CudaTransfer,
            [("pin_memory", "")] = AcceleratorResource.PinIfNeeded,
            [("_pin_memory", "")] = AcceleratorResource.PinCopy,
            [("_pin_memory", "out")] = AcceleratorResource.PinInto,
            [("record_stream", "")] = AcceleratorResource.RecordStream,
            [("_propagate_xla_data", "")] = AcceleratorResource.PropagateXla,
            [("_cufft_get_plan_cache_size", "")] = AcceleratorResource.ReadPlanCount,
            [("_cufft_get_plan_cache_max_size", "")] = AcceleratorResource.ReadPlanCapacity,
            [("_cufft_set_plan_cache_max_size", "")] = AcceleratorResource.ChangePlanCapacity,
            [("_cufft_clear_plan_cache", "")] = AcceleratorResource.ClearPlans
        }.ToFrozenDictionary();

    public static IEnumerable<(string Name, string Overload)> ResourceSignatures => Resources.Keys;

    public static AcceleratorResource? ResourceCommand(LibrarySchema schema) =>
        schema is { Dialect: "aten", Domain: "aten", Since: null, Deprecated: false } &&
        Resources.TryGetValue((schema.Name, schema.Overload), out var command) &&
        ReferenceEquals(schema, Resolve(schema.Name, schema.Overload)) ? command : null;
}
