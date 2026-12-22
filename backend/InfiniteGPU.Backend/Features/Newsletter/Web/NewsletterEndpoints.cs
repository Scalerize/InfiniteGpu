using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using InfiniteGPU.Backend.Features.Newsletter.Application;
using InfiniteGPU.Backend.Features.Newsletter.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Newsletter.Web;

internal static class NewsletterEndpoints
{
    internal const string Client = "newsletter-resend";
    private const string Policy = "public-newsletter";

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record SubscriptionRequest(string? Email);
    private sealed record NewsletterError(string Code);

    internal static void AddNewsletter(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<NewsletterOptions>().Bind(config.GetSection("Newsletter"))
            .Validate(options => options.IsValid(), "Check Newsletter API credentials, segment and request limits.")
            .ValidateOnStart();

        services.AddScoped<RegistrationStore>();
        services.AddScoped<IRegistrationStore>(sp => sp.GetRequiredService<RegistrationStore>());
        services.AddHostedService<RegistrationWorker>();
        services.AddScoped<Subscribe>();
        services.AddSingleton<EnrollmentLocks>();
        services.AddHttpClient<INewsletterAudience, ResendAudience>(Client, (sp, http) =>
        {
            var settings = sp.GetRequiredService<IOptions<NewsletterOptions>>().Value;
            http.BaseAddress = new Uri("https://api.resend.com/");
            http.DefaultRequestHeaders.UserAgent.ParseAdd("InfiniteGPU/1.2");
            if (settings.Enabled)
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
            http.Timeout = Timeout.InfiniteTimeSpan;
            http.MaxResponseContentBufferSize = 64 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            MaxConnectionsPerServer = 3
        });

        var origins = config.GetRequiredSection("Frontend").Get<FrontendOptions>()!.NetworkStatsOrigins;
        services.AddCors(options => options.AddPolicy(Policy, policy => policy.WithOrigins(origins)
            .WithMethods("POST").WithHeaders("Content-Type").SetPreflightMaxAge(TimeSpan.FromMinutes(10))));
        services.AddRateLimiter(options => options.AddPolicy(Policy, http =>
            RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = http.RequestServices.GetRequiredService<IOptions<NewsletterOptions>>().Value.RequestsPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                })));
    }

    internal static void MapNewsletter(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/newsletter").WithTags("Newsletter").AllowAnonymous()
            .RequireCors(Policy).RequireRateLimiting(Policy);
        group.MapPost("/subscribe", SubscribeAsync)
            .WithMetadata(new RequestSizeLimitAttribute(2048))
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status429TooManyRequests)
            .Produces(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<Results<NoContent, BadRequest<NewsletterError>, StatusCodeHttpResult>> SubscribeAsync(
        HttpContext context, SubscriptionRequest request, Subscribe subscribe, IOptions<FrontendOptions> frontend, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.Headers.TryGetValue("Origin", out var origin)
            && (origin.Count != 1 || !frontend.Value.NetworkStatsOrigins.Contains(origin[0], StringComparer.OrdinalIgnoreCase)))
            return TypedResults.StatusCode(StatusCodes.Status403Forbidden);

        var email = request.Email?.Trim();
        if (string.IsNullOrEmpty(email) || email.Length > 254 || email.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            || !MailAddress.TryCreate(email, out var address) || address.Address != email || address.User.Length > 64
            || !address.Host.Contains('.') || Uri.CheckHostName(address.Host) != UriHostNameType.Dns)
            return TypedResults.BadRequest(new NewsletterError("invalid_email"));

        return await subscribe.HandleAsync(email, ct) switch
        {
            EnrollmentOutcome.Accepted or EnrollmentOutcome.PreviouslyUnsubscribed => TypedResults.NoContent(),
            EnrollmentOutcome.Invalid => TypedResults.BadRequest(new NewsletterError("invalid_email")),
            EnrollmentOutcome.Busy => TypedResults.StatusCode(StatusCodes.Status429TooManyRequests),
            _ => TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable)
        };
    }
}
