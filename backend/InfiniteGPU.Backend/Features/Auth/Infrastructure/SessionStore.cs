using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

/// <summary>One read per active principal and TTL, even with concurrent SignalR and REST requests.</summary>
public sealed class SessionStore(IOptions<JwtOptions> options, SocketSessions? sockets = null) : IJwtSessionCache, IDisposable
{
    private sealed record Stamp(string? Value);
    private sealed class Slot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long Version;
    }
    private static readonly Func<AppDbContext, string, CancellationToken, Task<Stamp?>> ActiveStamp =
        EF.CompileAsyncQuery((AppDbContext db, string id, CancellationToken ct) =>
            db.Users.Where(u => u.Id == id && u.IsActive).Select(u => new Stamp(u.SecurityStamp)).SingleOrDefault());

    private readonly Slot[] _slots = Enumerable.Range(0, 64).Select(_ => new Slot()).ToArray();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = options.Value.MaxCachedSessions });
    private Slot For(string id) => _slots[StringComparer.Ordinal.GetHashCode(id) & (_slots.Length - 1)];

    public void Invalidate(string userId)
    {
        var slot = For(userId);
        lock (slot)
        {
            slot.Version++;
            _cache.Remove(userId);
        }
        sockets?.Invalidate(userId);
    }

    // Account reviews, private Studio data, payments and keys require the current account and stamp.
    internal ValueTask<bool> FreshAsync(AppDbContext db, string id, string? version, CancellationToken ct)
    {
        if (id.Length is < 1 or > 450 || version == null && !options.Value.AcceptLegacySessions)
            return ValueTask.FromResult(false);
        return MatchesAsync(db, id, version, ct);
    }

    internal static async ValueTask<bool> MatchesAsync(AppDbContext db, string id, string? version, CancellationToken ct)
    {
        var current = await ActiveStamp(db, id, ct);
        return current != null && (version == null || version == JwtService.Fingerprint(current.Value));
    }

    internal async ValueTask<bool> AcceptAsync(AppDbContext db, string id, string? version, CancellationToken ct)
    {
        if (id.Length is < 1 or > 450 || version == null && !options.Value.AcceptLegacySessions) return false;
        if (!_cache.TryGetValue<string>(id, out var current))
        {
            var slot = For(id);
            await slot.Gate.WaitAsync(ct);
            try
            {
                if (!_cache.TryGetValue(id, out current))
                {
                    long before;
                    lock (slot) before = slot.Version;
                    if (await ActiveStamp(db, id, ct) is not { } found) return false;
                    current = JwtService.Fingerprint(found.Value);
                    lock (slot)
                    {
                        if (before != slot.Version) return false;
                        _cache.Set(id, current, new MemoryCacheEntryOptions
                        {
                            Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(options.Value.SessionCacheSeconds)
                        });
                    }
                }
            }
            finally { slot.Gate.Release(); }
        }
        // Older signed clients did not carry a stamp. They age out at their original expiration.
        return version == null || string.Equals(version, current, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _cache.Dispose();
        foreach (var slot in _slots) slot.Gate.Dispose();
    }
}
