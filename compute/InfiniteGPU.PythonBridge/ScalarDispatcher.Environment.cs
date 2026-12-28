using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using R = InfiniteGPU.Runtime.EnvironmentRead;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class ScalarDispatcher
{
    private readonly nint _torch;

    internal EnvironmentRead Dependency(nint target)
    {
        if (!_functions.TryGetValue(target, out var schema)) return R.None;
        if (AtenOperations.IsTensorMap(schema) || AtenOperations.IsTensorComparison(schema)) return R.TensorKeys;
        return AtenOperations.QueryKindOf(schema) is { } query ? ModelEnvironment.Dependency(query) : R.None;
    }

    // Read only what this FX graph uses. A training callback can re-enter the same graph with
    // gradient recording or autocast changed, even when every input descriptor is identical.
    internal ModelEnvironment Capture(Frame f, EnvironmentRead requested)
    {
        if (requested == R.None) return default;
        var enabled = R.None;
        bool Needs(R flag) => (requested & flag) != 0;
        void Flag(R flag, nint value)
        {
            if (f.Type(value) != _boolean) throw Invalid();
            if (Frame.Int64(value) != 0) enabled |= flag;
        }
        string? cpu = Needs(R.CpuCapability)
            ? Frame.Name(f.Invoke(f.Attr(f.Attr(_torch, "backends"), "cpu"), "get_cpu_capability")) : null;
        if (Needs(R.NnPackAvailable))
            Flag(R.NnPackAvailable, f.Invoke(f.Attr(f.Attr(_torch, "backends"), "nnpack"), "is_available"));
        if (Needs(R.CudnnFlattenWeight))
            Flag(R.CudnnFlattenWeight, f.Invoke(_torch, "_use_cudnn_rnn_flatten_weight"));
        if (Needs(R.VulkanAvailable)) Flag(R.VulkanAvailable, f.Invoke(_torch, "is_vulkan_available"));
        if (Needs(R.CpuAutocast)) Flag(R.CpuAutocast, f.Invoke(_torch, "is_autocast_enabled", f.String("cpu")));
        if (Needs(R.DeviceAutocast)) Flag(R.DeviceAutocast, f.Invoke(_torch, "is_autocast_enabled", f.String("cuda")));
        if (Needs(R.GradEnabled)) Flag(R.GradEnabled, f.Invoke(_torch, "is_grad_enabled"));
        if (Needs(R.FlashAttention | R.MathAttention))
        {
            var backends = f.Attr(f.Attr(_torch, "backends"), "cuda");
            if (Needs(R.FlashAttention)) Flag(R.FlashAttention, f.Invoke(backends, "flash_sdp_enabled"));
            if (Needs(R.MathAttention)) Flag(R.MathAttention, f.Invoke(backends, "math_sdp_enabled"));
        }
        if (Needs(R.Tracing) && f.Invoke(f.Attr(_torch, "_C"), "_get_tracing_state") != _none)
            enabled |= R.Tracing;
        if (!Needs(R.AutocastType)) return new(requested, enabled, cpu);
        return new(requested, enabled, cpu,
            TypeOf(f.Invoke(_torch, "get_autocast_dtype", f.String("cpu"))),
            TypeOf(f.Invoke(_torch, "get_autocast_dtype", f.String("cuda"))));
    }
}
