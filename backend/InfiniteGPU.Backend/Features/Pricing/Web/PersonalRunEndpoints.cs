using InfiniteGPU.Backend.Features.Pricing.Application;

namespace InfiniteGPU.Backend.Features.Pricing.Web;

internal static class PersonalRunEndpoints
{
    // A distinct URL fails closed against an older API. Only the authenticated app can
    // submit personal work. No request contains an account or provider ID.
    internal static RouteGroupBuilder MapPersonalRuns(this IEndpointRouteBuilder endpoints, string prefix) =>
        endpoints.MapGroup(prefix).RequireAuthorization().AddEndpointFilter(static async (call, next) =>
        {
            var run = call.HttpContext.RequestServices.GetRequiredService<RunContext>();
            if (run.KeyId != null) return TypedResults.Forbid();
            run.Personal = true;
            return await next(call);
        });
}
