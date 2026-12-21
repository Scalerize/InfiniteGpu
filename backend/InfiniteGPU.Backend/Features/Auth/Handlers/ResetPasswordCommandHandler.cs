using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Shared.Services;

namespace InfiniteGPU.Backend.Features.Auth.Handlers;

internal sealed class ResetPasswordCommandHandler(AuthStore store, IJwtSessionCache sessions)
{
    internal async Task<bool> Handle(ResetPasswordCommand command, CancellationToken ct)
    {
        var id = await store.ResetAsync(command, ct);
        if (id is null) return false;
        sessions.Invalidate(id);
        return true;
    }
}
