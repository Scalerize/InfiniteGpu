using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Newsletter.Application;
using InfiniteGPU.Backend.Features.Newsletter.Infrastructure;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Handlers;

internal sealed class RegisterCommandHandler(AuthStore store, JwtService jwt,
    IOptions<NewsletterOptions> newsletter, IRegistrationSignal registrations)
{
    internal async Task<string?> Handle(ConfirmRegistration request, CancellationToken ct)
    {
        var identity = await store.RegisterAsync(request, ct);
        if (identity is null) return null;
        // The account and its registration are committed before the worker can be signalled.
        if (newsletter.Value.Enabled) registrations.Notify();
        return jwt.GenerateJwtToken(identity.Id, identity.UserName, identity.Email, identity.SecurityStamp);
    }
}
