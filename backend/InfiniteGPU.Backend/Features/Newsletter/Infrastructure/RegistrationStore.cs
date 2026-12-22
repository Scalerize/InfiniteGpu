using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Newsletter.Application;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Newsletter.Infrastructure;

internal sealed class RegistrationStore(AppDbContext db, TimeProvider time) : IRegistrationStore
{
    private sealed record Candidate(string UserId, string Email, DateTime DueUtc, int Attempts,
        DateTime? ConsentUtc, Guid? InitialContactId);

    internal sealed record Claim(string UserId, string Email, Guid LeaseId, int Attempt,
        bool OptIn, Guid? InitialContactId);

    private static readonly Func<AppDbContext, DateTime, CancellationToken, Task<Candidate?>> Due =
        EF.CompileAsyncQuery((AppDbContext context, DateTime now, CancellationToken ct) =>
            context.NewsletterRegistrations
                .Where(r => r.NextAttemptUtc != null && r.NextAttemptUtc <= now &&
                    r.User.IsActive && r.User.Email != null)
                .OrderBy(r => r.NextAttemptUtc).ThenBy(r => r.UserId)
                .Select(r => new Candidate(r.UserId, r.User.Email!, r.NextAttemptUtc!.Value,
                    r.Attempts, r.ConsentUtc, r.InitialContactId))
                .FirstOrDefault());

    public async Task<bool> RequestInitialOptInAsync(Guid contactId, CancellationToken ct)
    {
        if (contactId == Guid.Empty) return false;
        var now = time.GetUtcNow().UtcDateTime;
        // Only a completed initial suppression can be activated, once. Keep its remote
        // identity until the activation finishes, including across a temporary outage.
        var count = await db.NewsletterRegistrations
            .Where(r => r.InitialContactId == contactId && r.ConsentUtc == null &&
                r.SucceededUtc != null && r.NextAttemptUtc == null && r.LeaseId == null &&
                r.User.IsActive && r.User.Email != null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.ConsentUtc, now)
                .SetProperty(r => r.NextAttemptUtc, now)
                .SetProperty(r => r.Attempts, 0)
                .SetProperty(r => r.SucceededUtc, (DateTime?)null), ct);
        return count == 1;
    }

    internal async Task<Claim?> ClaimAsync(TimeSpan lease, CancellationToken ct)
    {
        while (true)
        {
            var now = time.GetUtcNow().UtcDateTime;
            var row = await Due(db, now, ct);
            if (row is null) return null;

            var leaseId = Guid.NewGuid();
            var expires = now + lease;
            var count = await db.NewsletterRegistrations
                .Where(r => r.UserId == row.UserId && r.NextAttemptUtc == row.DueUtc &&
                    r.Attempts == row.Attempts && r.ConsentUtc == row.ConsentUtc &&
                    r.User.IsActive && r.User.Email == row.Email)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(r => r.LeaseId, leaseId)
                    .SetProperty(r => r.NextAttemptUtc, expires)
                    .SetProperty(r => r.Attempts, r => r.Attempts + 1), ct);
            if (count == 1)
                return new Claim(row.UserId, row.Email, leaseId, row.Attempts + 1,
                    row.ConsentUtc.HasValue, row.InitialContactId);
            // A competing worker won the claim or the account changed. Read the next eligible row.
        }
    }

    internal async Task<bool> FinishAsync(Claim claim, EnrollmentResult result, TimeSpan retryDelay,
        CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var retry = result.Outcome is EnrollmentOutcome.Busy or EnrollmentOutcome.Unavailable;
        var suppressed = result.Outcome == EnrollmentOutcome.CreatedSuppressed &&
            !claim.OptIn && result.ContactId is Guid id && id != Guid.Empty;
        Guid? initial = retry ? claim.InitialContactId : suppressed ? result.ContactId : null;
        DateTime? due = retry ? now + retryDelay : null;
        DateTime? success = suppressed ||
            result.Outcome is EnrollmentOutcome.Accepted or EnrollmentOutcome.PreviouslyUnsubscribed ? now : null;

        // A worker resuming after another process reclaimed an expired lease must not
        // overwrite that process's result or restore a consumed contact ID.
        var count = await db.NewsletterRegistrations
            .Where(r => r.UserId == claim.UserId && r.LeaseId == claim.LeaseId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.SucceededUtc, success)
                .SetProperty(r => r.InitialContactId, initial)
                .SetProperty(r => r.NextAttemptUtc, due)
                .SetProperty(r => r.LeaseId, (Guid?)null), ct);
        return count == 1;
    }
}
