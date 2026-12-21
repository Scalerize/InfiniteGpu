using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Hub;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

/// <summary>Only small, immutable geometry and revision descriptors ever enter the app service.</summary>
public sealed class ModelCatalog(HubClient hub, IOptions<LanguageOptions> options) : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = options.Value.MetadataCacheEntries });
    private readonly SemaphoreSlim _lookups = new(4);
    public async Task<HubRevision> ResolveAsync(string repository, string? revision, CancellationToken ct)
    {
        if (!HubRevision.ValidName(repository) || revision != null && !HubRevision.ValidCommit(revision))
            throw new ArgumentException("Expected owner/model and an optional full 40-character commit.");
        string key = $"{repository}@{revision}";
        if (_cache.TryGetValue<HubRevision>(key, out var cached) && cached != null) return cached;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(options.Value.ModelLookupSeconds));
        await _lookups.WaitAsync(limit.Token);
        try
        {
            if (_cache.TryGetValue<HubRevision>(key, out cached) && cached != null) return cached;
            var model = await hub.ResolveAsync(repository, revision, limit.Token);
            _cache.Set(key, model, new MemoryCacheEntryOptions().SetSize(1)
                .SetAbsoluteExpiration(revision == null ? TimeSpan.FromMinutes(2) : TimeSpan.FromHours(6)));
            return model;
        }
        finally { _lookups.Release(); }
    }

    public void Dispose()
    {
        _lookups.Dispose();
        _cache.Dispose();
    }
}
