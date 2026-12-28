using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Auth.Domain;
using InfiniteGPU.Backend.Features.Auth.Models;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal static class AuthQueries
{
    internal static readonly Func<AppDbContext, byte[], CancellationToken, Task<Guid?>> Reservation =
        EF.CompileAsyncQuery((AppDbContext db, byte[] hash, CancellationToken ct) =>
            db.RegistrationChallenges.Where(r => r.AddressHash == hash).Select(r => (Guid?)r.Id).SingleOrDefault());

    internal static readonly Func<AppDbContext, byte[], CancellationToken, Task<byte[]?>> ChallengeCode =
        EF.CompileAsyncQuery((AppDbContext db, byte[] hash, CancellationToken ct) =>
            db.RegistrationChallenges.Where(r => r.AddressHash == hash).Select(r => r.ProtectedCode).SingleOrDefault());

    internal static readonly Func<AppDbContext, string, CancellationToken, Task<bool>> EmailTaken =
        EF.CompileAsyncQuery((AppDbContext db, string email, CancellationToken ct) =>
            db.Users.Any(u => u.NormalizedEmail == email));

    // SignInManager and UserManager may update lockout, password hashes, stamps and other Identity
    // state. Pass a fully tracked user to their EF store. Never attach a partial user for writing.
    internal static readonly Func<AppDbContext, string, CancellationToken, Task<ApplicationUser?>> Credential =
        EF.CompileAsyncQuery((AppDbContext db, string email, CancellationToken ct) =>
            db.Users.AsTracking().Where(u => u.IsActive && u.NormalizedEmail == email &&
                !db.Users.Any(other => other.IsActive && other.NormalizedEmail == email && other.Id != u.Id))
                .SingleOrDefault());

    internal static readonly Func<AppDbContext, string, CancellationToken, Task<ResetTarget?>> ResetRecipient =
        EF.CompileAsyncQuery((AppDbContext db, string email, CancellationToken ct) =>
            db.Users.Where(u => u.IsActive && u.NormalizedEmail == email && u.Email != null &&
                !db.Users.Any(other => other.IsActive && other.NormalizedEmail == email && other.Id != u.Id))
                .Select(u => new ResetTarget(u.Id, u.Email!, u.SecurityStamp)).SingleOrDefault());

    internal static readonly Func<AppDbContext, string, CancellationToken, Task<UpdateCurrentUserResponse?>> Profile =
        EF.CompileAsyncQuery((AppDbContext db, string id, CancellationToken ct) =>
            db.Users.Where(u => u.Id == id && u.IsActive)
                .Select(u => new UpdateCurrentUserResponse(u.Id, u.FirstName, u.LastName, u.Email)).SingleOrDefault());

    internal static readonly Func<AppDbContext, string, CancellationToken, Task<AuthIdentity?>> CreatedAccount =
        EF.CompileAsyncQuery((AppDbContext db, string id, CancellationToken ct) =>
            db.Users.Where(u => u.Id == id && u.IsActive)
                .Select(u => new AuthIdentity(u.Id, u.UserName, u.Email, u.SecurityStamp)).SingleOrDefault());
}
