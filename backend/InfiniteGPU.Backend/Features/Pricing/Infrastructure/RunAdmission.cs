using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Microsoft.EntityFrameworkCore;
using Job = InfiniteGPU.Backend.Data.Entities.Task;
using State = InfiniteGPU.Contracts.Models.TaskStatus;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Features.Pricing.Infrastructure;

internal static class RunAdmission
{
    private sealed record Wallet(decimal Balance, decimal Reserved, bool Duplicate, bool Replayed);
    private sealed record Quota(bool Restricted, bool Synthetic, decimal? Limit, decimal Used);
    private static readonly Func<AppDbContext, string, Guid, Guid?, string?, CancellationToken, Task<Wallet?>> Funds =
        EF.CompileAsyncQuery((AppDbContext db, string owner, Guid id, Guid? key, string? replay, CancellationToken ct) =>
            db.Users.TagWith("Pricing.Funds").Where(u => u.Id == owner && u.IsActive)
                .Select(u => new Wallet(u.Balance,
                    db.Tasks.Where(t => t.UserId == u.Id && t.PricingJson != null &&
                        (t.Status == State.Pending || t.Status == State.Assigned || t.Status == State.InProgress))
                        .Sum(t => t.EstimatedCost),
                    db.Tasks.Any(t => t.UserId == u.Id && t.Id == id),
                    replay != null && db.Tasks.Any(t => t.UserId == u.Id && t.BillingKeyId == key && t.ReplayKey == replay)))
                .SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid, DateTime, DateTime, CancellationToken, Task<Quota?>> Budget =
        EF.CompileAsyncQuery((AppDbContext db, string owner, Guid key, DateTime start, DateTime now, CancellationToken ct) =>
            db.ApiKeys.TagWith("Pricing.Budget").Where(k => k.UserId == owner && k.Id == key && k.IsActive &&
                    (k.ExpiresAtUtc == null || k.ExpiresAtUtc > now))
                .Select(k => new Quota(k.TemplatesOnly, k.Synthetic, k.MonthlyLimitUsd,
                    db.Tasks.Where(t => t.BillingKeyId == k.Id && t.UserId == owner && t.CreatedAt >= start)
                        .Sum(t => t.ChargedUsd ?? (t.Status == State.Failed ? 0m : t.EstimatedCost))))
                .SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid, Guid, int, CancellationToken, Task<bool>> Permitted =
        EF.CompileAsyncQuery((AppDbContext db, string owner, Guid key, Guid template, int version, CancellationToken ct) =>
            db.RequestTemplates.TagWith("Pricing.Permitted").Any(t => t.UserId == owner && t.Id == template && t.PublishedVersion == version &&
                t.State == TemplateState.Published && t.ApiKeyId == key));

    // One slot per submitted example until the parent is terminal. A single native prompt has no
    // TaskItem row. Its slot must count once even when the planner assigns many layers or retries.
    private static readonly Func<AppDbContext, string, Guid, CancellationToken, Task<int>> Pending =
        EF.CompileAsyncQuery((AppDbContext db, string owner, Guid template, CancellationToken ct) =>
            db.Tasks.TagWith("Pricing.Pending").Where(t => t.UserId == owner && t.TemplateId == template &&
                    (t.Status == State.Pending || t.Status == State.Assigned || t.Status == State.InProgress))
                .SelectMany(t => t.Items.DefaultIfEmpty()).Count());

    internal sealed record LegacyDebit(string Owner, string? Stamp, decimal RequiredBalance);
    private sealed record Account(decimal Balance, string? Stamp);
    private static readonly Func<AppDbContext, string, CancellationToken, Task<Account?>> LegacyAccount =
        EF.CompileAsyncQuery((AppDbContext db, string owner, CancellationToken ct) =>
            db.Users.TagWith("Pricing.LegacyAccount").Where(u => u.Id == owner && u.IsActive)
                .Select(u => new Account(u.Balance, u.ConcurrencyStamp)).SingleOrDefault());

    private static readonly Func<AppDbContext, string, CancellationToken, Task<decimal>> ActiveHolds =
        EF.CompileAsyncQuery((AppDbContext db, string owner, CancellationToken ct) =>
            db.Tasks.TagWith("Pricing.ActiveHolds").Where(t => t.UserId == owner && t.PricingJson != null &&
                    (t.Status == State.Pending || t.Status == State.Assigned || t.Status == State.InProgress))
                .Sum(t => t.EstimatedCost));

    // Legacy jobs have no reservation of their own. Read the stamp first, then the holds, before
    // locking a task. A later admission changes that stamp. The dispatch transaction must compare
    // it on debit and retry a conflict, without waiting on other tasks while holding a write lock.
    internal static async Task<LegacyDebit?> CheckLegacyDebitAsync(AppDbContext db, string owner, decimal debit,
        CancellationToken ct)
    {
        var account = await LegacyAccount(db, owner, ct);
        if (account == null || debit <= 0 || account.Balance < debit) return null;
        var required = debit + await ActiveHolds(db, owner, ct);
        return account.Balance >= required ? new LegacyDebit(owner, account.Stamp, required) : null;
    }

    // Active tasks themselves are holds. Cancellation, terminal failure and final settlement free the
    // unused amount atomically. The account stamp serializes holds with cash-outs and other submissions.
    internal static async Task SaveAsync(AppDbContext db, Job task, FrozenPrice price, RunContext? context,
        CancellationToken ct, Func<CancellationToken, Task>? insertItems = null,
        int bulkItemCount = 0)
    {
        var scope = context ?? new RunContext();
        if (scope.Target != RunTarget.Network && ((scope.KeyId.HasValue || scope.StudioTurn != null) != scope.TemplateId.HasValue || task.FillBindingsViaApi))
            throw new AdmissionException(403, "Use a signed-in session or a published template for this destination.");
        if (scope.Quote is { } accepted)
        {
            if (accepted.Limit != price.Limit || accepted.OutputLimit != price.OutputLimit || accepted.Unit != price.Unit ||
                accepted.Profile != price.Profile)
                throw new AdmissionException(409, "Requested work changed. Refresh the quote.");
            price = accepted;
        }
        task.Personal = scope.Personal;
        task.Mixed = scope.Mixed;
        price = scope.PriceForTarget(price);
        if (scope.Ceiling.HasValue && price.Maximum > scope.Ceiling)
            throw new AdmissionException(402, "The quote exceeds max_cost_usd.");
        task.PricingJson = price.Freeze();
        task.EstimatedCost = price.Maximum;
        task.ReferenceHourly = price.ConservativeHourly;
        task.BillingKeyId = scope.KeyId;
        task.TemplateId = scope.TemplateId;
        task.TemplateVersion = scope.Version;
        task.ReplayKey = scope.ReplayKey;
        task.RequestHash = scope.RequestHash;
        if (scope.Items.Length > 0) task.Items = scope.Items;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var stamp = Guid.NewGuid().ToString();
            if (await db.Users.Where(u => u.Id == task.UserId && u.IsActive)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.ConcurrencyStamp, stamp), token) != 1)
                throw new UnauthorizedAccessException();
            var wallet = await Funds(db, task.UserId, task.Id, scope.KeyId, scope.ReplayKey, token)
                ?? throw new UnauthorizedAccessException();
            // A concurrent request can win after the initial replay lookup and reserve the last funds.
            // Let the caller read the winner and verify the request digest before checking any new hold.
            if (wallet.Replayed) throw new AdmissionException(409, "This request was already submitted.");
            if (!task.Personal && !wallet.Duplicate && wallet.Balance - wallet.Reserved < task.EstimatedCost)
                throw new AdmissionException(402, "Insufficient available balance for this reservation.");
            if (scope.KeyId is Guid key)
            {
                var now = task.CreatedAt;
                var month = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                var budget = await Budget(db, task.UserId, key, month, now, token)
                    ?? throw new AdmissionException(401, "Inactive key.");
                task.Synthetic = budget.Synthetic;
                if (scope.TemplateId is Guid template)
                {
                    var incoming = insertItems == null ? Math.Max(1, task.Items.Count) : bulkItemCount;
                    if (scope.TemplateQueueLimit <= 0 || incoming <= 0)
                        throw new InvalidOperationException("Template admission requires a queue limit and item count.");
                    if (!wallet.Duplicate && await Pending(db, task.UserId, template, token) > scope.TemplateQueueLimit - incoming)
                        throw new AdmissionException(429, "Too many queued examples for this template.");
                    if (!await Permitted(db, task.UserId, key, template, scope.Version ?? 0, token))
                        throw new AdmissionException(409, "Template changed during admission.");
                }
                else if (budget.Restricted) throw new AdmissionException(403, "Use a published template.");
                if (!wallet.Duplicate && budget.Limit is decimal limit && budget.Used + price.Maximum > limit)
                    throw new AdmissionException(429, "Monthly API key limit reached.");
                if (scope.Uploads.Length > 0 && !wallet.Duplicate)
                {
                    var uploads = scope.Uploads;
                    var source = scope.TemplateId ?? scope.UploadGroup ?? throw new AdmissionException(422, "Missing upload group.");
                    var version = scope.Version ?? 0;
                    var changed = await db.TemplateUploads.Where(u => uploads.Contains(u.Id) && u.ApiKeyId == key &&
                            u.TemplateId == source && u.Version == version && u.TaskId == null && u.ExpiresUtc > now)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.TaskId, task.Id), token);
                    if (changed != uploads.Length) throw new AdmissionException(409, "An input is no longer available.");
                }
            }
            if (scope.StudioTurn is { } turn && !wallet.Duplicate)
            {
                if (await Pending(db, task.UserId, scope.TemplateId!.Value, token) >= scope.TemplateQueueLimit)
                    throw new AdmissionException(429, "Too many queued requests in this studio.");
                var updated = await db.StudioConversations.Where(c => c.Id == turn.ConversationId && !c.Archived &&
                        c.TemplateId == scope.TemplateId && c.Version == scope.Version && c.Studio.UserId == task.UserId &&
                        c.Studio.Kind == TemplateKind.Studio && c.Studio.State == TemplateState.Published &&
                        c.Studio.PublishedVersion == c.Version && c.Turns.Count == turn.Position)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.UpdatedAtUtc, task.CreatedAt), token);
                if (updated != 1) throw new AdmissionException(409, "Studio or conversation changed. Refresh and retry.");
                turn.TaskId = task.Id;
                db.StudioTurns.Add(turn);
            }
            db.Tasks.Add(task);
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, token);
            if (insertItems != null) await insertItems(token);
            await tx.CommitAsync(token);
            db.ChangeTracker.AcceptAllChanges();
        }, ct);
    }
}
