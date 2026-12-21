using System.Data;
using InfiniteGPU.Backend.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Finance.Infrastructure;

internal sealed partial class FinanceStore(AppDbContext db, TimeProvider time)
{
    internal DateTime Now => time.GetUtcNow().UtcDateTime;
    internal Task<Wallet?> FindWalletAsync(string user, CancellationToken ct) =>
        FinanceQueries.WalletByOwner(db, user, ct);

    private Task<T?> AtomicAsync<T>(Func<CancellationToken, Task<T?>> work, CancellationToken ct) where T : class =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            try
            {
                var result = await work(token);
                if (result is null) return null;
                await db.SaveChangesAsync(token);
                await tx.CommitAsync(token);
                return result;
            }
            catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
            {
                return null;
            }
            finally { db.ChangeTracker.Clear(); }
        }, ct);

    private async Task<bool> ApplyBalanceAsync(string user, decimal delta, CancellationToken ct)
    {
        if (delta == 0) return true;
        var stamp = Guid.NewGuid().ToString();
        return await db.Users.Where(u => u.Id == user)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.Balance, u => u.Balance + delta)
                .SetProperty(u => u.ConcurrencyStamp, stamp), ct) == 1;
    }

    internal async Task<bool> LinkAccountAsync(string user, string account, string country, CancellationToken ct)
    {
        var stamp = Guid.NewGuid().ToString();
        var changed = await db.Users.Where(u => u.Id == user && u.IsActive &&
                (u.StripeConnectedAccountId == null || u.StripeConnectedAccountId == ""))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.StripeConnectedAccountId, account)
                .SetProperty(u => u.Country, u => u.Country ?? country)
                .SetProperty(u => u.ConcurrencyStamp, stamp), ct);
        if (changed == 1) return true;
        return (await FindWalletAsync(user, ct))?.ConnectedAccountId == account;
    }
}
