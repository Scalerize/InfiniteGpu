using System.Security.Claims;
using InfiniteGPU.Backend.Shared.Services;

namespace InfiniteGPU.Backend.Features.Auth.Endpoints;

public static partial class AuthEndpoints
{
    private static void MapApiKeyEndpoint(RouteGroupBuilder group) =>
        group.MapGet("/api-key", GetApiKeyAsync).RequireAuthorization();

    private static async Task<IResult> GetApiKeyAsync(ClaimsPrincipal principal, ApiKeyAuthenticationService keys,
        HttpResponse response, CancellationToken ct)
    {
        response.Headers.CacheControl = "private, no-store";
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return Results.Unauthorized();
        var key = await keys.GetLatestAsync(owner, ct);
        return key == null ? Results.NotFound(new { Error = "No active API key found." }) : Results.Ok(new { ApiKey = key });
    }
}
