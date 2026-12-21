using System.Security.Cryptography;
using InfiniteGPU.Backend.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

// Exercise the same Identity password hasher when a credential cannot be checked.
// The synthetic user and hash exist only in process memory and are never accepted as a login.
internal sealed class UnknownAccountCheck
{
    private readonly ApplicationUser _user = new();
    private readonly PasswordHasher<ApplicationUser> _hasher;
    private readonly string _dummy;

    public UnknownAccountCheck(IOptions<PasswordHasherOptions> options)
    {
        _hasher = new PasswordHasher<ApplicationUser>(options);
        _dummy = _hasher.HashPassword(_user, RandomNumberGenerator.GetHexString(64));
    }

    internal void Verify(string password) => _hasher.VerifyHashedPassword(_user, _dummy, password);
}
