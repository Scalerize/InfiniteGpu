using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Identity;

namespace InfiniteGPU.Backend.Features.Auth.Handlers;

internal sealed class ForgotPasswordCommandHandler(AuthAdmission admission, ILookupNormalizer normalizer)
{
    internal bool Handle(ForgotPasswordCommand command) =>
        normalizer.NormalizeEmail(EmailAddressPolicy.ForLookup(command.Email)) is { Length: > 0 } address && admission.TryQueue(address);
}
