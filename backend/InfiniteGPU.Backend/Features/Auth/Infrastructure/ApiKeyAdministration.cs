using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Auth.Application;
using Microsoft.EntityFrameworkCore;
using ApiKey = InfiniteGPU.Backend.Data.Entities.ApiKey;
using TemplateState = InfiniteGPU.Backend.Data.Entities.TemplateState;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal sealed class KeyGenerator(ApiKeyProtector secrets) : IKeyGenerator
{
    public (IssuedKeyDto Response, KeyMaterial Stored) Generate()
    {
        var secret = ApiKeyProtector.Generate();
        var id = Guid.NewGuid();
        var prefix = secret[..16];
        return (new IssuedKeyDto(id, prefix, secret), new KeyMaterial(id, prefix, secrets.Fingerprint(secret)));
    }
}

internal sealed class ApiKeyAdministration(AppDbContext db, TimeProvider time) : IKeyAdministration
{
    private sealed record Source(string? Name, bool Restricted, bool Synthetic, decimal? Limit, DateTime? Expires, bool Pending);

    private static readonly Func<AppDbContext, string, DateTime, int, IAsyncEnumerable<KeyRow>> List =
        EF.CompileAsyncQuery((AppDbContext d, string user, DateTime month, int skip) =>
            d.ApiKeys.TagWith("ApiKeys.List").Where(k => k.UserId == user && k.User.IsActive)
                .OrderByDescending(k => k.CreatedAtUtc).ThenBy(k => k.Id).Skip(skip).Take(51)
                .Select(k => new KeyRow(k.Id, k.Description, k.Prefix, k.CreatedAtUtc, k.LastUsedAtUtc,
                    k.ExpiresAtUtc, k.IsActive, k.TemplatesOnly, k.Synthetic, k.MonthlyLimitUsd,
                    d.Tasks.Where(t => t.BillingKeyId == k.Id && t.UserId == user && t.CreatedAt >= month)
                        .Sum(t => t.ChargedUsd ?? (t.Status == Contracts.Models.TaskStatus.Failed ? 0m : t.EstimatedCost)),
                    k.RotatedFromId, d.RequestTemplates.Count(t => t.UserId == user &&
                        t.ApiKeyId == k.Id && t.State != TemplateState.Archived))));

    private static readonly Func<AppDbContext, string, Guid, DateTime, CancellationToken, Task<Source?>> Original =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id, DateTime now, CancellationToken ct) =>
            d.ApiKeys.Where(k => k.UserId == user && k.Id == id && k.User.IsActive && k.IsActive &&
                    (k.ExpiresAtUtc == null || k.ExpiresAtUtc > now))
                .Select(k => new Source(k.Description, k.TemplatesOnly, k.Synthetic, k.MonthlyLimitUsd, k.ExpiresAtUtc,
                    d.ApiKeys.Any(n => n.UserId == user && n.IsActive && (n.ExpiresAtUtc == null || n.ExpiresAtUtc > now) &&
                        (n.RotatedFromId == id || k.RotatedFromId == n.Id))))
                .SingleOrDefault());

    public ValueTask<KeyRow[]> ListAsync(KeyPage query, DateTime month, CancellationToken ct) =>
        List(db, query.Owner, month, query.Offset).ToArrayAsync(ct);

    public Task<KeyOutcome> InsertAsync(IssueKey command, KeyMaterial material, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            // The original, its remaining lifetime and pending rotations are read only after acquiring
            // the same account lock as revocation, template publication and admission.
            if (!await LockOwnerAsync(db, command.Owner, token)) return KeyOutcome.InactiveOwner;
            var now = time.GetUtcNow().UtcDateTime;
            Source settings;
            if (command.PreviousId is Guid id)
            {
                var old = await Original(db, command.Owner, id, now, token);
                if (old == null) return KeyOutcome.Missing;
                if (old.Pending) return KeyOutcome.PendingRotation;
                settings = old;
            }
            else
            {
                if (command.Definition is not { } create || create.ExpiresAtUtc?.UtcDateTime <= now) return KeyOutcome.Invalid;
                settings = new Source(create.Name, create.TemplatesOnly, create.Synthetic,
                    create.MonthlyLimitUsd, create.ExpiresAtUtc?.UtcDateTime, false);
            }
            var key = new ApiKey
            {
                Id = material.Id, UserId = command.Owner, Description = settings.Name ?? "API key",
                Prefix = material.Prefix, Key = material.Fingerprint, CreatedAtUtc = now, ExpiresAtUtc = settings.Expires,
                MonthlyLimitUsd = settings.Limit, TemplatesOnly = settings.Restricted,
                Synthetic = settings.Synthetic, RotatedFromId = command.PreviousId
            };
            var entry = db.ApiKeys.Add(key);
            try
            {
                await db.SaveChangesAsync(token);
                await tx.CommitAsync(token);
                return KeyOutcome.Success;
            }
            finally { entry.State = EntityState.Detached; }
        }, ct);

    public Task<KeyResult<RevokedKeyDto>> RevokeAsync(RevokeKey command, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var (owner, id, replacement) = command;
            if (!await LockOwnerAsync(db, owner, token)) return new KeyResult<RevokedKeyDto>(KeyOutcome.InactiveOwner);
            var now = time.GetUtcNow().UtcDateTime;
            var count = await db.ApiKeys.Where(k => k.Id == id && k.UserId == owner && k.IsActive &&
                    (replacement == null || db.ApiKeys.Any(n => n.Id == replacement && n.RotatedFromId == id &&
                        n.UserId == owner && n.IsActive && n.Id != id && n.TemplatesOnly == k.TemplatesOnly &&
                        n.Synthetic == k.Synthetic && n.MonthlyLimitUsd == k.MonthlyLimitUsd &&
                        (n.ExpiresAtUtc == null || n.ExpiresAtUtc > now))))
                .ExecuteUpdateAsync(setters => setters.SetProperty(k => k.IsActive, false), token);
            if (count != 1) return new KeyResult<RevokedKeyDto>(KeyOutcome.Missing);
            var templates = await db.RequestTemplates.Where(t => t.UserId == owner && t.ApiKeyId == id &&
                    t.State != TemplateState.Archived)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.ApiKeyId, replacement)
                    .SetProperty(t => t.State, t => replacement == null && t.State == TemplateState.Published
                        ? TemplateState.Paused : t.State)
                    .SetProperty(t => t.Revision, t => t.Revision + 1)
                    .SetProperty(t => t.UpdatedAtUtc, now), token);
            if (templates < 0) throw new InvalidOperationException("Failed to update template assignments.");
            await tx.CommitAsync(token);
            return new KeyResult<RevokedKeyDto>(KeyOutcome.Success, new RevokedKeyDto(templates));
        }, ct);

    internal static async Task<bool> LockOwnerAsync(AppDbContext db, string owner, CancellationToken ct)
    {
        var stamp = Guid.NewGuid().ToString();
        return await db.Users.Where(u => u.Id == owner && u.IsActive)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.ConcurrencyStamp, stamp), ct) == 1;
    }
}
