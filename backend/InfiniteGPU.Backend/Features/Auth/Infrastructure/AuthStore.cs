using System.Data;
using System.Security.Cryptography;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Features.Auth.Domain;
using InfiniteGPU.Backend.Features.Auth.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ApiKey = InfiniteGPU.Backend.Data.Entities.ApiKey;
using ApplicationUser = InfiniteGPU.Backend.Data.Entities.ApplicationUser;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal sealed class AuthStore(AppDbContext db, UserManager<ApplicationUser> users,
    SignInManager<ApplicationUser> signIn, UnknownAccountCheck unknown, TimeProvider time)
{
    internal async Task<AuthIdentity?> LoginAsync(LoginCommand command, CancellationToken ct)
    {
        var email = users.NormalizeEmail(command.Email.Trim());
        var user = email is null ? null : await AuthQueries.Credential(db, email, ct);
        if (user is null || user.TwoFactorEnabled || user.LockoutEnabled && user.LockoutEnd > time.GetUtcNow())
        {
            unknown.Verify(command.Password);
            return null;
        }
        ct.ThrowIfCancellationRequested();
        var result = await signIn.CheckPasswordSignInAsync(user, command.Password, lockoutOnFailure: true);
        return result.Succeeded ? new AuthIdentity(user.Id, user.UserName, user.Email, user.SecurityStamp) : null;
    }

    internal Task<AuthIdentity?> RegisterAsync(RegisterCommand command, CancellationToken ct)
    {
        var userId = Guid.NewGuid().ToString("D");
        var retry = false;
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            // Recover from a successful commit whose acknowledgement was lost.
            if (retry && await AuthQueries.CreatedAccount(db, userId, token) is { } previous) return previous;
            retry = true;
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            try
            {
                var user = new ApplicationUser
                {
                    Id = userId, Email = command.Email.Trim(), UserName = command.UserName.Trim(), IsActive = true
                };
                var value = $"pk-{user.Id[..8]}-{RandomNumberGenerator.GetHexString(32, lowercase: true)}";
                user.ApiKeys.Add(new ApiKey
                {
                    Id = Guid.NewGuid(), UserId = user.Id, Prefix = value[..16], Key = value,
                    Description = "Default requestor key", CreatedAtUtc = time.GetUtcNow().UtcDateTime
                });

                // Identity validates the unique normalized email within this transaction. Its EF store
                // persists the new user and the related initial API key in the same SaveChanges.
                var result = await users.CreateAsync(user, command.Password);
                if (!result.Succeeded) return null;
                await tx.CommitAsync(token);
                return new AuthIdentity(user.Id, user.UserName, user.Email, user.SecurityStamp);
            }
            catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
            {
                return null;
            }
            finally { db.ChangeTracker.Clear(); }
        }, ct);
    }

    internal async Task<string?> ResetAsync(ResetPasswordCommand command, CancellationToken ct)
    {
        var email = users.NormalizeEmail(command.Email.Trim());
        var user = email is null ? null : await AuthQueries.Credential(db, email, ct);
        if (user is null) return null;
        ct.ThrowIfCancellationRequested();
        try
        {
            // Identity persists the new security stamp, hash and cleared lockout together only
            // after it has verified the reset token and the current password policy.
            user.AccessFailedCount = 0;
            user.LockoutEnd = null;
            var result = await users.ResetPasswordAsync(user, command.Token, command.NewPassword);
            return result.Succeeded ? user.Id : null;
        }
        finally { db.ChangeTracker.Clear(); }
    }

    internal async Task<UpdateCurrentUserResponse?> UpdateProfileAsync(UpdateCurrentUserCommand request,
        CancellationToken ct)
    {
        var first = NormalizeName(request.FirstName);
        var last = NormalizeName(request.LastName);
        var stamp = Guid.NewGuid().ToString();
        var count = await db.Users.Where(u => u.Id == request.UserId && u.IsActive)
            .ExecuteUpdateAsync(setters =>
            {
                setters.SetProperty(u => u.ConcurrencyStamp, stamp);
                if (request.FirstName is not null) setters.SetProperty(u => u.FirstName, first);
                if (request.LastName is not null) setters.SetProperty(u => u.LastName, last);
            }, ct);
        return count == 1 ? await AuthQueries.Profile(db, request.UserId, ct) : null;
    }

    private static string? NormalizeName(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
