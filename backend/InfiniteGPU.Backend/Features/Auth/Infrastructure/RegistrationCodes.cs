using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Auth.Commands;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RegistrationChallenge = InfiniteGPU.Backend.Data.Entities.RegistrationChallenge;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal sealed class RegistrationCodes(AppDbContext db, IDataProtectionProvider protection,
    IOptions<AuthOptions> options, TimeProvider time)
{
    internal sealed class Ticket(Guid id, string code)
    {
        public Guid Id { get; } = id;
        public string Code { get; } = code;
    }

    private static byte[] AddressHash(RegisterCommand account) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(account.Email.ToUpperInvariant()));

    private IDataProtector Scope(RegisterCommand account, Guid id) =>
        protection.CreateProtector("InfiniteGPU.Registration.v1", id.ToString("N"),
            account.UserName.Trim(), account.SubscribeToNewsletter ? "subscribe" : "account");

    internal async Task<Ticket?> ReserveAsync(RegisterCommand account, CancellationToken ct)
    {
        var address = AddressHash(account);
        var now = time.GetUtcNow().UtcDateTime;
        var id = Guid.NewGuid();
        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var payload = Scope(account, id).Protect(Encoding.ASCII.GetBytes(code));
        var limits = options.Value;
        var expires = now.AddMinutes(limits.RegistrationLifetimeMinutes);
        var resend = now.AddSeconds(limits.RegistrationCooldownSeconds);

        await db.RegistrationChallenges.Where(row => row.ExpiresUtc <= now).OrderBy(row => row.ExpiresUtc)
            .Take(64).ExecuteDeleteAsync(ct);
        bool acquired = await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            // Lock the address (including a missing key) before deciding whether to insert or replace.
            int replaced = await db.RegistrationChallenges
                .Where(row => row.AddressHash == address && row.ResendUtc <= now)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Id, id)
                    .SetProperty(row => row.ProtectedCode, payload)
                    .SetProperty(row => row.ExpiresUtc, expires)
                    .SetProperty(row => row.ResendUtc, resend)
                    .SetProperty(row => row.AttemptsLeft, limits.RegistrationAttempts), token);
            if (replaced == 0)
            {
                if (await AuthQueries.Reservation(db, address, token) is Guid current)
                    return current == id; // Only a retry after our own successful commit.
                var row = new RegistrationChallenge
                {
                    AddressHash = address, Id = id, ProtectedCode = payload, ExpiresUtc = expires,
                    ResendUtc = resend, AttemptsLeft = limits.RegistrationAttempts
                };
                db.RegistrationChallenges.Add(row);
                try { await db.SaveChangesAsync(token); }
                finally { db.Entry(row).State = EntityState.Detached; }
            }
            await tx.CommitAsync(token);
            return true;
        }, ct);
        return acquired ? new Ticket(id, code) : null;
    }

    // The account transaction holds the update lock until commit, including for wrong guesses.
    internal async Task<bool> ConsumeAsync(ConfirmRegistration request, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Account transaction required.");
        var address = AddressHash(request.Account);
        var now = time.GetUtcNow().UtcDateTime;
        var target = db.RegistrationChallenges.Where(row => row.AddressHash == address &&
            row.Id == request.ChallengeId && row.ExpiresUtc > now);
        if (await target.Where(row => row.AttemptsLeft > 0)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.AttemptsLeft, row => row.AttemptsLeft - 1), ct) != 1)
            return false;

        var payload = await AuthQueries.ChallengeCode(db, address, ct);
        if (payload is null) return false;
        byte[] expected;
        try { expected = Scope(request.Account, request.ChallengeId).Unprotect(payload); }
        catch (CryptographicException) { return false; }
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(request.Code))) return false;
            return await target.ExecuteDeleteAsync(ct) == 1;
        }
        finally { CryptographicOperations.ZeroMemory(expected); }
    }
}
