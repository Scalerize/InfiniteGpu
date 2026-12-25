using InfiniteGPU.Backend.Features.Pricing.Application;

namespace InfiniteGPU.Backend.Features.Pricing.Web;

internal static class DesktopRunRoutes
{
    internal static readonly (string Prefix, RunTarget Target)[] Targets =
        [("personal", RunTarget.Personal), ("mixed", RunTarget.Mixed)];

    // A distinct URL fails closed against an older API. Only the authenticated app can
    // choose a destination directly. No request contains an account or provider ID.
    internal static RouteGroupBuilder MapDesktopRuns(this IEndpointRouteBuilder endpoints, string prefix, RunTarget target) =>
        endpoints.MapGroup(prefix).RequireAuthorization().AddEndpointFilter(async (call, next) =>
        {
            var run = call.HttpContext.RequestServices.GetRequiredService<RunContext>();
            if (run.KeyId != null) return TypedResults.Forbid();
            run.Target = target;
            return await next(call);
        });
}
