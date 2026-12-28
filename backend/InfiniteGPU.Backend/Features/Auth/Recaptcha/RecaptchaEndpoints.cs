using InfiniteGPU.Backend.Shared.Options;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Recaptcha;

internal static class RecaptchaEndpoints
{
    internal sealed record Status(bool Enabled);
    internal sealed record Failure(string Error);

    internal static IServiceCollection AddRecaptcha(this IServiceCollection services)
    {
        services.AddOptions<RecaptchaOptions>().BindConfiguration(RecaptchaOptions.Section)
            .ValidateDataAnnotations()
            .Validate(o => o.Valid(), "Check Recaptcha:Enabled, SiteKey, SecretKey, Hostname and MinimumScore.")
            .Validate<IOptions<FrontendOptions>>((o, frontend) => !o.Enabled ||
                    RecaptchaFrame.ValidOrigins(frontend.Value.AllowedOrigins, o.Hostname!),
                "Enable reCAPTCHA with explicit Frontend:AllowedOrigins distinct from Recaptcha:Hostname.")
            .ValidateOnStart();
        services.AddHttpClient(RecaptchaVerifier.Client).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, MaxResponseDrainSize = 0,
                ActivityHeadersPropagator = null
            });
        services.AddSingleton<RecaptchaVerifier>();
        return services;
    }

    internal static void MapRecaptcha(this RouteGroupBuilder group)
    {
        group.MapGet("/recaptcha", (IOptions<RecaptchaOptions> options) =>
            TypedResults.Ok(new Status(options.Value.Enabled))).AllowAnonymous().WithName("RecaptchaStatus");
        group.MapGet("/recaptcha/frame", RecaptchaFrame.Get).AllowAnonymous().WithName("RecaptchaFrame");
    }

    // Register after the credential admission filter, so rejected proofs and Google outages
    // consume the same limits as other attempts and never reach account or email handlers.
    internal static RouteHandlerBuilder RequireRecaptcha(this RouteHandlerBuilder route, RecaptchaAction action) =>
        route.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var services = http.RequestServices;
            if (!services.GetRequiredService<IOptions<RecaptchaOptions>>().Value.Enabled)
                return await next(context);
            var headers = http.Request.Headers;
            var origins = services.GetRequiredService<IOptions<FrontendOptions>>().Value.AllowedOrigins;
            if (headers.Origin.Count != 1 || !origins.Contains(headers.Origin[0], StringComparer.Ordinal) ||
                !headers.TryGetValue(RecaptchaVerifier.Header, out var values) || values.Count != 1)
                return Rejected();
            var decision = await services.GetRequiredService<RecaptchaVerifier>()
                .VerifyAsync(values[0], action, http.RequestAborted);
            if (decision == RecaptchaDecision.Unavailable)
                return TypedResults.Json(new Failure("The security check is unavailable. Try again shortly."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            if (decision != RecaptchaDecision.Allow) return Rejected();
            return await next(context);
        });

    private static BadRequest<Failure> Rejected() =>
        TypedResults.BadRequest(new Failure("The security check failed. Please try again."));
}
