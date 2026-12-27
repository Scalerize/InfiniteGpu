using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Hub;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

/// <summary>Share a decoder inspection across model selection, previews and submissions.
/// Only immutable descriptors enter the cache. Tensor directories and file bodies stay outside.</summary>
public sealed class ModelCatalog(HubClient hub, IOptions<LanguageOptions> options, HubReadPolicy? policy = null) : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = options.Value.MetadataCacheEntries });
    private readonly SemaphoreSlim[] _lookups = Enumerable.Range(0, options.Value.ConcurrentLookups)
        .Select(static _ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<HubRevision> ResolveAsync(string repository, string? revision, CancellationToken ct)
    {
        if (!HubLocation.Valid(repository) || revision != null && !HubRevision.ValidCommit(revision))
            throw new ArgumentException("Expected owner/model and an optional full 40-character commit.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(options.Value.ModelLookupSeconds));
        var bundle = await InspectAsync(repository, revision, limit.Token);
        return bundle.Decoder ?? throw new NotSupportedException("The selected model does not expose a distributed decoder.");
    }

    internal async Task<PipelineAdapter> PinAdapterAsync(PipelineAdapter adapter, CancellationToken ct)
    {
        if (!adapter.CanInspect() || adapter.IsValid()) throw new ArgumentException("Expected a public base to pin.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(options.Value.ModelLookupSeconds));
        string source = await hub.PinComponentAsync(adapter.Basis, limit.Token,
            (policy ?? new HubReadPolicy()) with { IncludeAlternatives = true });
        return adapter.AtRevision(source) ?? throw new InvalidDataException("Invalid base model revision.");
    }

    internal async Task<PipelineBundle> InspectAsync(string repository, string? revision, CancellationToken ct,
        IReadOnlyDictionary<string, string>? pins = null, PipelineAdapter? adapter = null)
    {
        var identity = ComponentSelection.Key(pins, adapter);
        var key = (repository, revision, identity);
        if (_cache.TryGetValue<PipelineBundle>(key, out var cached) && cached != null) return cached;
        // A per-repository lane also coalesces a latest lookup followed immediately by its pinned commit.
        var gate = _lookups[(uint)StringComparer.Ordinal.GetHashCode(repository) % (uint)_lookups.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue<PipelineBundle>(key, out cached) && cached != null) return cached;
            var read = ComponentSelection.Apply(policy ?? new HubReadPolicy(), pins, adapter) with { IncludeAlternatives = true };
            var bundle = (await hub.InspectAsync(repository, revision, ct, read)).ForCatalog();
            ComponentSelection.Check(pins, bundle.ComponentPins, adapter, bundle.Adapter);
            if (bundle.Decoder != null)
            {
                if (revision == null) Store(null, TimeSpan.FromMinutes(2));
                Store(bundle.Revision, TimeSpan.FromHours(6));
            }
            return bundle;

            void Store(string? commit, TimeSpan lifetime) =>
                _cache.Set((repository, commit, identity), bundle,
                    new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(lifetime));
        }
        finally { gate.Release(); }
    }

    public void Dispose()
    {
        foreach (var gate in _lookups) gate.Dispose();
        _cache.Dispose();
    }
}
