using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Web;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.OpenAI.Endpoints;

public static partial class OpenAiCompatibility
{
    private const string Policy = "completion-api";

    public static IServiceCollection AddOpenAiCompatibility(this IServiceCollection services, IConfiguration config)
    {
        services.TryAddScoped<RunContext>();
        services.TryAddScoped<ApiKeyAuthenticationService>();
        services.AddSingleton<CompletionFeed>();
        services.AddScoped<CompletionStore>();
        services.AddScoped<CompletionHandler>();
        services.AddScoped<CompletionAdmission>();
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, CompletionAuthentication>(
            CompletionAuthentication.SchemeName, _ => { });
        // The default native authentication handler must not try to parse a provider key as a JWT.
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            var previous = options.Events.OnMessageReceived;
            options.Events.OnMessageReceived = context =>
            {
                if (!context.Request.Path.StartsWithSegments("/v1") &&
                    !context.Request.Path.StartsWithSegments("/mcp")) return previous(context);
                context.NoResult();
                return Task.CompletedTask;
            };
        });
        var concurrency = config.GetRequiredSection("Inference").GetValue<int>(nameof(InferenceOptions.MaxConcurrentRequests));
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddConcurrencyLimiter(Policy, limit =>
            {
                limit.PermitLimit = concurrency;
                limit.QueueLimit = 0;
            });
            var previous = options.OnRejected;
            options.OnRejected = async (rejected, ct) =>
            {
                var http = rejected.HttpContext;
                if (!http.Request.Path.StartsWithSegments("/v1"))
                {
                    if (previous != null) await previous(rejected, ct);
                    return;
                }
                http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                http.Response.Headers.CacheControl = "private, no-store";
                http.Response.Headers.RetryAfter = "3";
                await http.Response.WriteAsJsonAsync(CompletionError.Busy().Body, ct);
            };
        });
        return services;
    }

    public static void MapOpenAiCompatibility(this IEndpointRouteBuilder endpoints)
    {
        var enableBrowser = endpoints.ServiceProvider.GetService<IOptions<CorsOptions>>()?
            .Value.GetPolicy(ProgrammaticAccess.BrowserPolicy) != null;
        var config = endpoints.ServiceProvider.GetRequiredService<IOptions<InferenceOptions>>().Value;
        var group = endpoints.MapGroup("/v1").WithTags("Text generation")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = CompletionAuthentication.SchemeName })
            .RequireRateLimiting(Policy).WithMetadata(new RequestSizeLimitAttribute(config.MaxBodyMiB * 1048576L))
            .AddEndpointFilter(TranslateAsync);
        if (enableBrowser) group.RequireCors(ProgrammaticAccess.BrowserPolicy);
        foreach (var status in new[] { 400, 401, 402, 403, 404, 409, 413, 415, 422, 429, 500, 503, 504 })
            group.WithMetadata(new ProducesResponseTypeMetadata(status, typeof(CompletionProblem), ["application/json"]));

        group.MapGet("/models", ListModels);
        group.MapGet("/models/{**model}", GetModel);
        new CompletionRoutes(chat: false).Map(group, "/completions");
        new CompletionRoutes(chat: true).Map(group, "/chat/completions");
    }

    private static Ok<ModelListDto> ListModels(IOptions<LanguageOptions> options) =>
        TypedResults.Ok(new ModelListDto("list", Array.ConvertAll(CompletionModel.All,
            model => ModelDescriptorDto.From(model, options.Value.EnableTools))));

    // Kestrel leaves %2F intact. Only consult the pinned catalog, never a file or URI.
    private static Ok<ModelDescriptorDto> GetModel([FromRoute] string model, IOptions<LanguageOptions> options) =>
        TypedResults.Ok(ModelDescriptorDto.From(CompletionModel.Find(model.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase)),
            options.Value.EnableTools));

    private sealed class CompletionRoutes(bool chat)
    {
        internal void Map(RouteGroupBuilder group, string route)
        {
            group.MapPost(route, SubmitAsync).Produces(StatusCodes.Status200OK, contentType: "text/event-stream");
            group.MapGet(route + "/{id}", ReadAsync);
            group.MapPost(route + "/{id}/cancel", CancelAsync);
        }

        private Task<Results<Ok<CompletionResponseDto>, Accepted<PendingCompletionDto>, EmptyHttpResult>> SubmitAsync(
            HttpContext http, [FromServices] CompletionHandler handler) => handler.SubmitAsync(http, chat);

        private Task<Results<Ok<CompletionResponseDto>, Accepted<PendingCompletionDto>>> ReadAsync(
            HttpContext http, [FromRoute] string id, [FromServices] CompletionHandler handler) =>
            handler.GetAsync(http, id, chat);

        private Task<Ok<CancelledCompletionDto>> CancelAsync(HttpContext http, [FromRoute] string id,
            [FromServices] CompletionHandler handler, [FromServices] TaskAssignmentService dispatcher) =>
            handler.CancelAsync(http, id, chat, dispatcher);
    }

    [LoggerMessage(4710, LogLevel.Warning, "Completion request failed ({Reason}, HTTP {Status}) on trace {TraceId}")]
    private static partial void RequestFailed(ILogger logger, string reason, int status, string traceId);

    private static JsonHttpResult<CompletionProblem> Error(CompletionError error) =>
        TypedResults.Json(error.Body, statusCode: error.Status);

    private static async ValueTask<object?> TranslateAsync(EndpointFilterInvocationContext call, EndpointFilterDelegate next)
    {
        var http = call.HttpContext;
        var response = http.Response;
        response.Headers.CacheControl = "private, no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        if (http.RequestServices.GetRequiredService<ApiKeyAuthenticationService>().Scope.TemplatesOnly)
            return Error(CompletionError.Restricted());
        try { return await next(call); }
        catch (Exception ex) when (http.RequestAborted.IsCancellationRequested &&
            ex is OperationCanceledException or IOException) { return TypedResults.Empty; }
        catch (Exception ex)
        {
            var problem = ex switch
            {
                CompletionError known => known,
                AdmissionException denied => new CompletionError(denied.Status, "admission_refused", denied.Message),
                UnauthorizedAccessException => CompletionError.Unauthorized(),
                LanguageReplayConflict => CompletionError.Conflict(),
                InsufficientFundsException => new CompletionError(402, "insufficient_quota", "A positive balance is required."),
                BadHttpRequestException { StatusCode: 413 } => new CompletionError(413, "request_too_large", "Request body too large."),
                BadHttpRequestException or ArgumentException => CompletionError.Invalid(null, "Invalid request or unsupported context."),
                InvalidOperationException e when e.Message.StartsWith("Insufficient memory", StringComparison.Ordinal) =>
                    new CompletionError(409, "insufficient_capacity", "No placement satisfies the worker and memory limits."),
                HttpRequestException or NotSupportedException => new CompletionError(503, "model_unavailable", "Model metadata unavailable."),
                OperationCanceledException or TimeoutException => new CompletionError(504, "timeout", "The generation deadline expired."),
                _ => new CompletionError(500, "server_error", "Could not complete the request.")
            };
            if (problem.Status >= 500)
                RequestFailed(http.RequestServices.GetRequiredService<ILogger<CompletionHandler>>(),
                    ex.GetType().Name, problem.Status, http.TraceIdentifier);
            if (!response.HasStarted)
            {
                if (problem.Status == 429) response.Headers.RetryAfter = "3";
                if (problem.Status == 401) response.Headers.WWWAuthenticate = "Bearer";
                return Error(problem);
            }
            if (!http.RequestAborted.IsCancellationRequested && response.ContentType?.StartsWith("text/event-stream") == true)
            {
                try { await CompletionStream.ErrorAsync(response, problem, http.RequestAborted); }
                catch (Exception closed) when (closed is OperationCanceledException or IOException) { }
            }
            return TypedResults.Empty;
        }
    }
}
