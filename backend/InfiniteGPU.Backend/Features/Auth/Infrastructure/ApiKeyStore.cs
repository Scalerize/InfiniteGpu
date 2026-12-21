using InfiniteGPU.Backend.Data;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal static class ApiKeyStore
{
    internal sealed record Entry(Guid Id, string Owner, string Value, DateTime? LastUsed);

    // Keep the index predicate sargable. SQL collation can be insensitive, so check exact bytes in the handler.
    internal static readonly Func<AppDbContext, string, CancellationToken, Task<Entry?>> Active =
        EF.CompileAsyncQuery((AppDbContext db, string key, CancellationToken ct) =>
            db.ApiKeys.Where(k => k.Key == key && k.IsActive && k.User.IsActive)
                .Select(k => new Entry(k.Id, k.UserId, k.Key, k.LastUsedAtUtc)).SingleOrDefault());

    internal static readonly Func<AppDbContext, string, CancellationToken, Task<string?>> Latest =
        EF.CompileAsyncQuery((AppDbContext db, string owner, CancellationToken ct) =>
            db.ApiKeys.Where(k => k.UserId == owner && k.IsActive && k.User.IsActive)
                .OrderByDescending(k => k.CreatedAtUtc).ThenByDescending(k => k.Id)
                .Select(k => k.Key).FirstOrDefault());

    internal static async Task TouchAsync(AppDbContext db, Entry key, DateTime now, DateTime cutoff, CancellationToken ct)
    {
        if (key.LastUsed >= cutoff) return;
        var count = await db.ApiKeys.Where(k => k.Id == key.Id && k.UserId == key.Owner && k.IsActive &&
            (k.LastUsedAtUtc == null || k.LastUsedAtUtc < cutoff))
            .ExecuteUpdateAsync(setters => setters.SetProperty(k => k.LastUsedAtUtc, now), ct);
        // Zero is expected if another caller refreshed the timestamp between authentication and telemetry.
        if (count is < 0 or > 1) throw new InvalidOperationException("Failed to update API usage metadata.");
    }
}
