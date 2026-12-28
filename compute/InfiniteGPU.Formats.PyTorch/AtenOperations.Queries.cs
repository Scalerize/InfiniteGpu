using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static readonly FrozenDictionary<(string Name, string Overload), ModelQuery> Queries =
        new Dictionary<(string, string), ModelQuery>
        {
            [("__is__", "")] = ModelQuery.Is,
            [("__isnot__", "")] = ModelQuery.IsNot,
            [("_assert_scalar", "")] = ModelQuery.Assert,
            [("_unwrap_optional", "")] = ModelQuery.Unwrap,
            [("hash", "generic")] = ModelQuery.Hash,
            [("sym_constrain_range", "")] = ModelQuery.Range,
            [("sym_constrain_range_for_size", "")] = ModelQuery.SizeRange,
            [("device", "")] = ModelQuery.ParseDevice,
            [("device", "with_index")] = ModelQuery.IndexedDevice,
            [("eq", "device")] = ModelQuery.DeviceEqual,
            [("ne", "device")] = ModelQuery.DeviceNotEqual,
            [("eq", "enum")] = ModelQuery.EnumEqual,
            [("ne", "enum")] = ModelQuery.EnumNotEqual,
            [("wait", "")] = ModelQuery.CompletedFuture,
            [("can_cast", "")] = ModelQuery.CanCast,
            [("promote_types", "")] = ModelQuery.Promote,
            [("result_type", "Scalar")] = ModelQuery.TensorScalar,
            [("result_type", "Scalar_Scalar")] = ModelQuery.ScalarPair,
            [("result_type", "Scalar_Tensor")] = ModelQuery.ScalarTensor,
            [("result_type", "Tensor")] = ModelQuery.TensorPair,
            [("_get_cpu_capability", "")] = ModelQuery.CpuCapability,
            [("_nnpack_available", "")] = ModelQuery.NnPackAvailable,
            [("_use_cudnn_rnn_flatten_weight", "")] = ModelQuery.CudnnFlattenWeight,
            [("is_vulkan_available", "")] = ModelQuery.VulkanAvailable,
            [("is_autocast_cpu_enabled", "")] = ModelQuery.CpuAutocast,
            [("is_autocast_enabled", "")] = ModelQuery.DeviceAutocast,
            [("get_autocast_dtype", "")] = ModelQuery.AutocastType,
            [("is_grad_enabled", "")] = ModelQuery.GradEnabled,
            [("_get_tracing_state", "")] = ModelQuery.Tracing,
            [("is_scripting", "")] = ModelQuery.Scripting,
            [("has_torch_function", "")] = ModelQuery.HasTorchFunction,
            [("_fused_sdp_choice", "")] = ModelQuery.AttentionBackend,
            [("_use_cudnn_ctc_loss", "")] = ModelQuery.CtcListLengths,
            [("_use_cudnn_ctc_loss", "Tensor")] = ModelQuery.CtcTensorLengths,
        }.ToFrozenDictionary();

    public static IEnumerable<(string Name, string Overload)> QuerySignatures => Queries.Keys;

    public static ModelQuery? QueryKindOf(LibrarySchema schema)
    {
        if (schema is not { Dialect: "aten", Domain: "aten", Since: null, Deprecated: false, WritesState: false } ||
            !Queries.TryGetValue((schema.Name, schema.Overload), out var query) ||
            !ReferenceEquals(schema, Resolve(schema.Name, schema.Overload))) return null;
        return query;
    }
}
