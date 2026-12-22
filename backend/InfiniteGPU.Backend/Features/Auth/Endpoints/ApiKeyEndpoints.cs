using System.Security.Claims;
using InfiniteGPU.Backend.Features.Auth.Application;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace InfiniteGPU.Backend.Features.Auth.Endpoints;

public static partial class AuthEndpoints
{
    private sealed record KeyErrorDto(string Error);
    private sealed record HistoricalKeyDto(string ApiKey)
    {
        public override string ToString() => nameof(HistoricalKeyDto);
    }

    private static void MapKeys(IEndpointRouteBuilder endpoints, int maxBodyBytes)
    {
        var group = endpoints.MapGroup("/api/keys").WithTags("API keys").RequireAuthorization()
            .WithMetadata(new RequestSizeLimitAttribute(maxBodyBytes)).AddEndpointFilter(AuditAsync);
        group.MapGet("", ListKeysAsync).WithName("ListApiKeys");
        group.MapPost("", CreateKeyAsync).WithName("CreateApiKey");
        group.MapPost("/{id:guid}/rotate", RotateKeyAsync).WithName("RotateApiKey");
        group.MapPost("/{id:guid}/revoke", RevokeKeyAsync).WithName("RevokeApiKey");
    }

    private static void MapApiKeyEndpoint(RouteGroupBuilder group) =>
        group.MapGet("/api-key", GetApiKeyAsync).WithName("GetHistoricalApiKey").RequireAuthorization();

    private static async Task<Results<Ok<KeyListDto>, BadRequest, UnauthorizedHttpResult>> ListKeysAsync(
        ClaimsPrincipal principal, int? offset, ManageKeys keys, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return TypedResults.Unauthorized();
        var result = await keys.ListAsync(new KeyPage(owner, offset ?? 0), ct);
        return result == null ? TypedResults.BadRequest() : TypedResults.Ok(result);
    }

    private static async Task<Results<Created<IssuedKeyDto>, BadRequest<KeyErrorDto>, UnauthorizedHttpResult>> CreateKeyAsync(
        ClaimsPrincipal principal, [FromBody] CreateKey request, ManageKeys keys, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return TypedResults.Unauthorized();
        var result = await keys.IssueAsync(new IssueKey(owner, request, null), ct);
        if (result.Outcome == KeyOutcome.InactiveOwner) return TypedResults.Unauthorized();
        if (result.Value == null)
            return TypedResults.BadRequest(new KeyErrorDto("Use a name, a future expiry and a positive budget."));
        return TypedResults.Created($"/api/keys/{result.Value.Id}", result.Value);
    }

    private static async Task<Results<Created<IssuedKeyDto>, NotFound, Conflict<KeyErrorDto>, UnauthorizedHttpResult>> RotateKeyAsync(
        ClaimsPrincipal principal, Guid id, ManageKeys keys, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return TypedResults.Unauthorized();
        var result = await keys.IssueAsync(new IssueKey(owner, null, id), ct);
        if (result.Outcome == KeyOutcome.InactiveOwner) return TypedResults.Unauthorized();
        if (result.Outcome == KeyOutcome.PendingRotation)
            return TypedResults.Conflict(new KeyErrorDto("Finish the current rotation or revoke the pending replacement first."));
        if (result.Value == null) return TypedResults.NotFound();
        return TypedResults.Created($"/api/keys/{result.Value.Id}", result.Value);
    }

    private static async Task<Results<Ok<RevokedKeyDto>, NotFound, UnauthorizedHttpResult>> RevokeKeyAsync(
        ClaimsPrincipal principal, Guid id, Guid? replacement, ManageKeys keys, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return TypedResults.Unauthorized();
        var result = await keys.RevokeAsync(new RevokeKey(owner, id, replacement), ct);
        if (result.Outcome == KeyOutcome.InactiveOwner) return TypedResults.Unauthorized();
        return result.Value == null ? TypedResults.NotFound() : TypedResults.Ok(result.Value);
    }

    private static async Task<Results<Ok<HistoricalKeyDto>, NotFound<KeyErrorDto>, UnauthorizedHttpResult>> GetApiKeyAsync(
        ClaimsPrincipal principal, ApiKeyAuthenticationService keys, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return TypedResults.Unauthorized();
        var key = await keys.GetLatestAsync(owner, ct);
        return key == null ? TypedResults.NotFound(new KeyErrorDto("No active API key found.")) :
            TypedResults.Ok(new HistoricalKeyDto(key));
    }
}
