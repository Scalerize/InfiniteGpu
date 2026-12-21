using System.Security.Claims;
using System.Text.Encodings.Web;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.OpenAI.Endpoints;

/// <summary>The OpenAI SDK sends the InfiniteGPU key as Bearer. JWTs and alternative headers are not accepted here.</summary>
internal sealed class CompletionAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, ApiKeyAuthenticationService keys)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    internal const string SchemeName = "CompletionApiKey";

    internal static async Task<string?> ResolveAsync(HttpContext http, ApiKeyAuthenticationService keys, CancellationToken ct)
    {
        var headers = http.Request.Headers;
        if (headers.ContainsKey(ApiKeyAuthenticationService.ApiKeyHeaderName) || headers.Authorization.Count != 1 ||
            headers.Authorization[0] is not { Length: > 7 and <= 135 } auth ||
            !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || auth.AsSpan(7).ContainsAnyExceptInRange('!', '~') ||
            auth.Contains(',')) return null;
        var isolated = new HeaderDictionary { [ApiKeyAuthenticationService.ApiKeyHeaderName] = auth[7..] };
        return await keys.AuthenticateAsync(isolated, ct);
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var owner = await ResolveAsync(Context, keys, Context.RequestAborted);
        if (owner == null) return AuthenticateResult.Fail("An active InfiniteGPU API key is required.");
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, owner)], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        Response.Headers.CacheControl = "private, no-store";
        return Response.WriteAsJsonAsync(CompletionError.Unauthorized().Body, Context.RequestAborted);
    }
}
