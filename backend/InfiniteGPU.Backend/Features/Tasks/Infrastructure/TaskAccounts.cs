using InfiniteGPU.Backend.Data;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Tasks.Infrastructure;

internal static class TaskAccounts
{
    internal sealed record Admission(decimal Balance, string? ExistingDigest);

    // Both lookups use primary keys. A pre-upgrade task carries an empty digest and cannot be replayed.
    internal static readonly Func<AppDbContext, string, Guid, CancellationToken, Task<Admission?>> Submission =
        EF.CompileAsyncQuery((AppDbContext d, string id, Guid taskId, CancellationToken ct) =>
            d.Users.Where(u => u.Id == id && u.IsActive)
                .Select(u => new Admission(u.Balance, d.Tasks.Where(t => t.Id == taskId && t.UserId == id)
                    .Select(t => t.SubmissionSha256 ?? "").FirstOrDefault())).SingleOrDefault());

    internal static readonly Func<AppDbContext, string, CancellationToken, Task<decimal?>> ActiveBalance =
        EF.CompileAsyncQuery((AppDbContext d, string id, CancellationToken ct) =>
            d.Users.Where(u => u.Id == id && u.IsActive).Select(u => (decimal?)u.Balance).SingleOrDefault());
}
