using System.Security.Claims;
using System.Text.Encodings.Web;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Inference.Endpoints;

internal sealed class InferenceAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, ApiKeyAuthenticationService keys)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Name = "InferenceApiKey";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var id = await keys.AuthenticateAsync(Request.Headers, Context.RequestAborted);
        if (id == null) return AuthenticateResult.Fail("An active API key is required.");
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], Name));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Name));
    }
}
