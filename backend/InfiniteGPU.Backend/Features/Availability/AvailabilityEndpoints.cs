using InfiniteGPU.Backend.Features.Availability.Infrastructure;

namespace InfiniteGPU.Backend.Features.Availability;

internal static class AvailabilityEndpoints
{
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
            return Results.StatusCode(await probe.IsReadyAsync(ct)
                ? StatusCodes.Status204NoContent : StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous().ExcludeFromDescription();
    }

    private static IResult Alive(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        return Results.Text("InfiniteGPU");
    }
}
