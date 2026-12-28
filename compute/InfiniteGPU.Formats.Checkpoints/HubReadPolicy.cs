using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed record HubReadPolicy(int MaxHeaderBytes = 32 << 20, int MaxMetadataBytes = 192 << 20, int MaxFiles = 8192,
    IReadOnlyDictionary<string, string>? PinnedComponents = null)
{
    // Only the catalog requests public recovery hints. Workers replay a fixed selection.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IncludeAlternatives { get; init; }
    /// <summary>A catalog may resolve a unique declared public dependency. A worker
    /// requires the exact pins that were selected during inspection.</summary>
    public bool AutoResolveComponents { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PipelineAdapter? Adapter { get; init; }
    // Server configuration can include pins for unrelated families. Keep the
    // caller's explicit choices separate so they cannot silently be discarded.
    internal IReadOnlyDictionary<string, string>? SelectedComponents { get; init; }
    internal IReadOnlyDictionary<string, byte[]>? CheckpointHeaders { get; private init; }
    /// <summary>Maximum extra bytes to coalesce legacy metadata reads on the inspecting server.</summary>
    public int LegacyProbeBytes { get; init; }

    /// <summary>Workers use pinned headers or exact reads. Only repository inspection can prefetch unknown ranges.</summary>
    public HubReadPolicy ForWorker(IReadOnlyDictionary<string, byte[]>? headers) =>
        this with { CheckpointHeaders = headers ?? new Dictionary<string, byte[]>(), LegacyProbeBytes = 0 };
}
