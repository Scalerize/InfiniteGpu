using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using InfiniteGPU.Compute.Hub;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed class PipelineMetadataOptions
{
    [Range(2, 2048)] public int Capacity { get; set; } = 128;
    [Range(1, 32)] public int ConcurrentLookups { get; set; } = 4;
    [Range(1, 300)] public int LookupSeconds { get; set; } = 180;
    [Range(1, 60)] public int LatestMinutes { get; set; } = 5;
    [Range(1, 1440)] public int PinnedMinutes { get; set; } = 60;
}

/// <summary>Only public, immutable file descriptors are cached. No weights or user inputs.</summary>
internal sealed class PipelineMetadataCache(IOptions<PipelineMetadataOptions> options) : IDisposable
{
    private readonly MemoryCache _entries = new(new MemoryCacheOptions { SizeLimit = options.Value.Capacity });
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, options.Value.ConcurrentLookups)
        .Select(static _ => new SemaphoreSlim(1, 1)).ToArray();

    // Limit calls to the Hub and coalesce concurrent inspections of one revision.
    internal SemaphoreSlim Gate(string model, string? revision) =>
        _locks[(uint)HashCode.Combine(model, revision) % (uint)_locks.Length];
    internal TimeSpan Timeout { get; } = TimeSpan.FromSeconds(options.Value.LookupSeconds);

    internal bool TryGet(string model, string? revision, [NotNullWhen(true)] out PipelineBundle? value, string identity = "") =>
        _entries.TryGetValue((model, revision, identity), out value) && value != null;

    internal IReadOnlyDictionary<string, byte[]>? CheckpointHeaders(string uri)
    {
        const string prefix = "https://huggingface.co/", marker = "/tree/", suffix = "#pipeline";
        if (!uri.StartsWith(prefix, StringComparison.Ordinal)) return null;
        int end = uri.LastIndexOf(suffix, StringComparison.Ordinal);
        if (end < 0) return null;
        string identity = uri[(end + suffix.Length)..];
        if (identity.Length != 0)
        {
            if (identity.Length != 65 || identity[0] != '.') return null;
            identity = identity[1..];
        }
        int split = uri.LastIndexOf(marker, StringComparison.Ordinal);
        if (split <= prefix.Length || split + marker.Length >= end) return null;
        string model = uri[prefix.Length..split], revision = uri[(split + marker.Length)..end];
        return TryGet(model, revision, out var bundle, identity) && bundle.CacheKey == uri ? bundle.CheckpointHeaders() : null;
    }

    internal void Remember(string model, string? revision, PipelineBundle bundle, string identity = "")
    {
        string pinned = ComponentSelection.Key(bundle.ComponentPins, bundle.Adapter);
        if (revision == null) Store(model, null, bundle, options.Value.LatestMinutes, identity);
        if (identity != pinned) Store(model, bundle.Revision, bundle, options.Value.LatestMinutes, identity);
        Store(model, bundle.Revision, bundle, options.Value.PinnedMinutes, pinned);
    }

    private void Store(string model, string? revision, PipelineBundle bundle, int minutes, string identity) =>
        _entries.Set((model, revision, identity), bundle,
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(minutes)));

    public void Dispose()
    {
        foreach (var gate in _locks) gate.Dispose();
        _entries.Dispose();
    }
}
