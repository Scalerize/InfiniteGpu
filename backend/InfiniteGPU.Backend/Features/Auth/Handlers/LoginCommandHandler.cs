using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Shared.Services;

namespace InfiniteGPU.Backend.Features.Auth.Handlers;

internal sealed class LoginCommandHandler(AuthStore store, JwtService jwt)
{
    internal async Task<string?> Handle(LoginCommand command, CancellationToken ct)
    {
        var identity = await store.LoginAsync(command, ct);
        return identity is null ? null :
            jwt.GenerateJwtToken(identity.Id, identity.UserName, identity.Email, identity.SecurityStamp);
    }
}
