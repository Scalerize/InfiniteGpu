using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.AspNetCore.RateLimiting;

namespace InfiniteGPU.Backend.Features.Tasks.Endpoints;

public static class NetworkStatistics
{
    private const string Policy = "public-network-stats";
    private const string Route = "/api/tasks/network-stats";
    private sealed record NetworkActivityDto(int ConnectedNodes, int TotalProvidedTasks,
        int CompletionCountLastHour, DateTime MeasuredAtUtc);

    public static void AddNetworkStatistics(this IServiceCollection services, IConfiguration config)
    {
        var settings = config.GetRequiredSection("Frontend").Get<FrontendOptions>()!;
        if (settings.NetworkStatsOrigins.Any(s => !Uri.TryCreate(s, UriKind.Absolute, out var u) ||
            u.Scheme != Uri.UriSchemeHttps || u.GetLeftPart(UriPartial.Authority) != s || s.Contains('*')))
            throw new InvalidDataException("Network statistics require exact HTTPS origins.");
        services.AddCors(options => options.AddPolicy(Policy, policy =>
            policy.WithOrigins(settings.NetworkStatsOrigins).WithMethods("GET", "HEAD")));
        services.AddRateLimiter(options => options.AddConcurrencyLimiter(Policy, limit =>
        {
            limit.PermitLimit = 32;
            limit.QueueLimit = 0;
        }));
    }

    public static void MapNetworkStatistics(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Route, async (HttpContext http, ITaskHistory history, CancellationToken ct) =>
        {
            var stats = await history.IntakeAsync(ct);
            http.Response.Headers.CacheControl = "public, max-age=15, stale-while-revalidate=15";
            return TypedResults.Ok(new NetworkActivityDto(stats.ConnectedNodes, stats.TotalProvidedTasks,
                stats.CompletionCountLastHour, stats.MeasuredAtUtc));
        }).AllowAnonymous().RequireCors(Policy).RequireRateLimiting(Policy);
        // Latency measurement from a foreground desktop. No EF, payment data, location or third-party pings.
        endpoints.MapMethods(Route, ["HEAD"], (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return TypedResults.NoContent();
        }).AllowAnonymous().RequireCors(Policy).RequireRateLimiting(Policy);
    }
}
