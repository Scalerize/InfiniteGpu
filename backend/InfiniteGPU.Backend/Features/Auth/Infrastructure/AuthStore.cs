using System.Data;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Features.Auth.Domain;
using InfiniteGPU.Backend.Features.Auth.Models;
using InfiniteGPU.Backend.Features.Newsletter.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ApplicationUser = InfiniteGPU.Backend.Data.Entities.ApplicationUser;
using NewsletterRegistration = InfiniteGPU.Backend.Data.Entities.NewsletterRegistration;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal sealed class AuthStore(AppDbContext db, UserManager<ApplicationUser> users,
    SignInManager<ApplicationUser> signIn, UnknownAccountCheck unknown, TimeProvider time,
    IOptions<NewsletterOptions> newsletter)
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
                if (newsletter.Value.Enabled)
                {
                    // Identity saves this dependent with the new user, including on transaction retries.
                    var now = time.GetUtcNow().UtcDateTime;
                    user.NewsletterRegistration = new NewsletterRegistration
                    {
                        UserId = userId, CreatedUtc = now, NextAttemptUtc = now,
                        ConsentUtc = command.SubscribeToNewsletter ? now : null
                    };
                }
                // Programmatic credentials are created explicitly after the user signs in.
                var result = await users.CreateAsync(user, command.Password);
                if (!result.Succeeded) return null;
                await Acquisition.AcquisitionSession.BindAsync(db, command.AcquisitionCode, user.Id,
                    time.GetUtcNow().UtcDateTime, token);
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
