using System.Reflection;
using InfiniteGPU.Backend.Features.Availability.Infrastructure;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Availability;

internal static class AvailabilityEndpoints
{
    // Distinguish two releases that advertise the same worker protocol during a rolling update.
    private static readonly string? Build = ReadBuild();

    private static readonly string WorkerProtocol = HardwareCapabilitiesDto.ProfileProtocol
        .ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string? ReadBuild()
    {
        var version = typeof(AvailabilityEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        return version?.InformationalVersion.Split('+') is [_, { Length: >= 12 } revision] &&
            revision.Take(12).All(char.IsAsciiHexDigit) ? revision[..12] : null;
    }

    internal static void AddAvailability(this IServiceCollection services)
    {
        services.AddOptions<AvailabilityOptions>().BindConfiguration("Availability")
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<Readiness>();
    }

    internal static void MapAvailability(this IEndpointRouteBuilder endpoints)
    {
        string[] methods = [HttpMethods.Get, HttpMethods.Head];
        endpoints.MapMethods("/", methods, Alive).AllowAnonymous().ExcludeFromDescription();
        endpoints.MapMethods("/health/live", methods, Alive).AllowAnonymous().ExcludeFromDescription();
        endpoints.MapMethods("/health/ready", methods, async (HttpResponse response, Readiness probe, CancellationToken ct) =>
        {
            response.Headers.CacheControl = "no-store";
            if (!await probe.IsReadyAsync(ct)) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            // A rolling deployment can still serve probes from a healthy, older container.
            response.Headers["X-InfiniteGPU-Worker-Protocol"] = WorkerProtocol;
            if (Build != null) response.Headers["X-InfiniteGPU-Build"] = Build;
            return Results.StatusCode(StatusCodes.Status204NoContent);
        }).AllowAnonymous().ExcludeFromDescription();
    }

    private static IResult Alive(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        return Results.Text("InfiniteGPU");
    }
}
