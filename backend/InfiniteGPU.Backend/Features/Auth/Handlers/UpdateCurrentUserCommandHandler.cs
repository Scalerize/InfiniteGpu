using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Auth.Models;

namespace InfiniteGPU.Backend.Features.Auth.Handlers;

internal sealed class UpdateCurrentUserCommandHandler(AuthStore store)
{
    internal Task<UpdateCurrentUserResponse?> Handle(UpdateCurrentUserCommand command, CancellationToken ct) =>
        store.UpdateProfileAsync(command, ct);
}
