using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Source-runtime observations that can affect the model's control flow.
/// These values do not describe the accelerators elected to run a tensor operation.</summary>
[Flags]
public enum EnvironmentRead
{
    None = 0,
    CpuCapability = 1 << 0,
    NnPackAvailable = 1 << 1,
    CudnnFlattenWeight = 1 << 2,
    VulkanAvailable = 1 << 3,
    CpuAutocast = 1 << 4,
    DeviceAutocast = 1 << 5,
    AutocastType = 1 << 6,
    GradEnabled = 1 << 7,
    Tracing = 1 << 8,
    TensorKeys = 1 << 9,
    FlashAttention = 1 << 10,
    MathAttention = 1 << 11
}

public readonly record struct ModelEnvironment(EnvironmentRead Observed, EnvironmentRead Enabled,
    string? CpuCapability = null, ScalarType? CpuAutocast = null, ScalarType? DeviceAutocast = null)
{
    public static EnvironmentRead Dependency(ModelQuery op) => op switch
    {
        ModelQuery.CpuCapability => EnvironmentRead.CpuCapability,
        ModelQuery.NnPackAvailable => EnvironmentRead.NnPackAvailable,
        ModelQuery.CudnnFlattenWeight => EnvironmentRead.CudnnFlattenWeight,
        ModelQuery.VulkanAvailable => EnvironmentRead.VulkanAvailable,
        ModelQuery.CpuAutocast => EnvironmentRead.CpuAutocast,
        ModelQuery.DeviceAutocast => EnvironmentRead.DeviceAutocast,
        ModelQuery.AutocastType => EnvironmentRead.AutocastType,
        ModelQuery.GradEnabled => EnvironmentRead.GradEnabled,
        ModelQuery.Tracing => EnvironmentRead.Tracing,
        ModelQuery.AttentionBackend => EnvironmentRead.FlashAttention | EnvironmentRead.MathAttention,
        _ => EnvironmentRead.None
    };

    internal QueryValue Read(ModelQuery op, ReadOnlySpan<QueryValue> arguments)
    {
        var item = Dependency(op);
        if (item == EnvironmentRead.None || (Observed & item) == 0) throw Unsupported();
        if (item == EnvironmentRead.AutocastType)
        {
            var type = arguments switch
            {
                [{ Kind: QueryKind.Text, Text: "cpu" }] => CpuAutocast,
                [{ Kind: QueryKind.Text, Text: "cuda" }] => DeviceAutocast,
                _ => null
            };
            return type is ScalarType.BFloat16 or ScalarType.Float16 or ScalarType.Float32 or ScalarType.Float64
                ? new(type.Value) : throw Unsupported();
        }
        if (!arguments.IsEmpty) throw Unsupported();
        if (item == EnvironmentRead.CpuCapability)
            return CpuCapability is { Length: > 0 and <= 128 } text ? new(text) : throw Unsupported();
        return QueryValue.Boolean((Enabled & item) != 0);
    }

    private static NotSupportedException Unsupported() => new("Unobserved model environment or invalid arguments.");
}
