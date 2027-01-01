using System.Security.Claims;
using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using InfiniteGPU.Backend.Features.Pricing.Application;

namespace InfiniteGPU.Mcp;

internal static class ServerSettings
{
    internal const string ApiHost = "api.infinite-gpu.scalerize.fr";
    internal const string ApiOrigin = "https://" + ApiHost;
    internal const string StorageOrigin = "https://infinitegpu.blob.core.windows.net";
    internal const int RequestLimitBytes = 1 << 20;
    internal const int ResponseLimitBytes = 2 << 20;
    internal const int MaxConcurrent = 8;
    internal const int TimeoutSeconds = 90;
    internal const int TransferTimeoutSeconds = 600;
    internal const long MaxTransferBytes = int.MaxValue;
    internal const int MaxTransfers = 2048;
    internal const int TransferMinutes = 10;
}

internal sealed record Principal(string Subject, string Key, KeyInfo Info)
{
    public override string ToString() => nameof(Principal);

    // Reuse only the request scope authenticated by the public API handler. Do not retain the bearer in a ticket or a claim.
    internal static Principal Current(HttpContext? context)
    {
        if (context?.User.Identity is not { IsAuthenticated: true, AuthenticationType: CompletionAuthentication.SchemeName } ||
            context.User.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner ||
            context.Request.Headers.Authorization is not { Count: 1 } headers ||
            headers[0] is not { Length: > 7 } auth || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new ApiFailure(401);

        var run = context.RequestServices.GetRequiredService<RunContext>();
        if (run.KeyId is not { } id || id == Guid.Empty) throw new ApiFailure(403);
        return new(owner, auth[7..], new KeyInfo(id, run.TemplatesOnly, run.Synthetic));
    }
}
