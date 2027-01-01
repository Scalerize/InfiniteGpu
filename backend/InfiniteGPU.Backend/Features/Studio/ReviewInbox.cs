using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Studio;

/// <summary>Authenticated requests for human review, never a self-service destructive operation.</summary>
internal sealed class ReviewInbox(AppDbContext db, TimeProvider time)
{
    internal sealed record Receipt(Guid Id);

    private sealed record ActiveAccount(Guid? OpenRequest);

    private static readonly Func<AppDbContext, string, ReviewKind, Guid?, CancellationToken, Task<ActiveAccount?>> Open =
        EF.CompileAsyncQuery((AppDbContext context, string user, ReviewKind kind, Guid? task, CancellationToken ct) =>
            context.Users.TagWith("Review.Open").Where(u => u.Id == user && u.IsActive)
                .Select(u => new ActiveAccount(context.ReviewRequests.Where(r => r.UserId == u.Id &&
                    r.Kind == kind && r.TaskId == task && r.ResolvedAtUtc == null)
                    .Select(r => (Guid?)r.Id).SingleOrDefault())).SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid, Guid, Guid, CancellationToken, Task<bool>> Completed =
        EF.CompileAsyncQuery((AppDbContext context, string user, Guid id, Guid thread, Guid task, CancellationToken ct) =>
            context.StudioConversations.TagWith("Review.CompletedTurn").Any(c => c.Id == thread && c.TemplateId == id &&
                !c.Archived && c.Studio.UserId == user && c.Studio.Kind == TemplateKind.Studio &&
                c.Studio.State != TemplateState.Archived &&
                c.Turns.Any(t => context.Tasks.Any(x => x.Id == task && (x.ToolRootId ?? x.Id) == t.TaskId &&
                    x.UserId == user && x.User.IsActive && x.Status == State.Completed))));

    internal async Task<Receipt> ReportAsync(string owner, Guid studio, Guid thread, Guid task, CancellationToken ct)
    {
        if (!await Completed(db, owner, studio, thread, task, ct)) throw new KeyNotFoundException();
        return await SubmitAsync(owner, ReviewKind.StudioContent, task, ct);
    }

    internal Task<Receipt> RequestDeletionAsync(string owner, CancellationToken ct) =>
        SubmitAsync(owner, ReviewKind.AccountDeletion, null, ct);

    private async Task<Receipt> SubmitAsync(string owner, ReviewKind kind, Guid? task, CancellationToken ct)
    {
        var account = await Open(db, owner, kind, task, ct) ?? throw new UnauthorizedAccessException();
        if (account.OpenRequest is Guid existing) return new(existing);
        var item = new ReviewRequest
        {
            Id = Guid.NewGuid(), UserId = owner, Kind = kind, TaskId = task,
            RequestedAtUtc = time.GetUtcNow().UtcDateTime
        };
        db.ReviewRequests.Add(item);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.Entry(item).State = EntityState.Detached;
            if (await Open(db, owner, kind, task, ct) is { OpenRequest: Guid winner }) return new(winner);
            throw;
        }
        return new(item.Id);
    }
}
