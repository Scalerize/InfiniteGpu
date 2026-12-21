using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Infrastructure;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.OpenAI.Endpoints;

public static class OpenAiCompatibility
{
    private const string Policy = "completion-api";

    public static IServiceCollection AddOpenAiCompatibility(this IServiceCollection services, IConfiguration config)
    {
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
                if (!context.Request.Path.StartsWithSegments("/v1")) return previous(context);
                context.NoResult();
                return Task.CompletedTask;
            };
        });
        var concurrency = config.GetRequiredSection("Inference").GetValue<int>(nameof(InferenceOptions.MaxConcurrentRequests));
        services.AddRateLimiter(options =>
        {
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
        var config = endpoints.ServiceProvider.GetRequiredService<IOptions<InferenceOptions>>().Value;
        var group = endpoints.MapGroup("/v1").WithTags("Text generation")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = CompletionAuthentication.SchemeName })
            .RequireRateLimiting(Policy).WithMetadata(new RequestSizeLimitAttribute(config.MaxBodyMiB * 1048576L))
            .AddEndpointFilter(TranslateAsync);
        group.MapGet("/models", () => Results.Ok(new { @object = "list", data = CompletionModel.All.Select(m => m.Descriptor) }));
        // SDK path segments escape the Hugging Face owner separator. Kestrel leaves %2F intact.
        // Only consult the pinned catalog. A model identifier is never interpreted as a file or URI.
        group.MapGet("/models/{**model}", (string model) => Results.Ok(
            CompletionModel.Find(model.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase)).Descriptor));
        foreach (bool chat in new[] { false, true })
        {
            var route = chat ? "/chat/completions" : "/completions";
            group.MapPost(route, (HttpContext http, CompletionHandler handler) => handler.SubmitAsync(http, chat));
            group.MapGet(route + "/{id}", (HttpContext http, string id, CompletionHandler handler) => handler.GetAsync(http, id, chat));
            group.MapPost(route + "/{id}/cancel", (HttpContext http, string id,
                CompletionHandler handler, TaskAssignmentService dispatcher) => handler.CancelAsync(http, id, chat, dispatcher));
        }
    }

    private static async ValueTask<object?> TranslateAsync(EndpointFilterInvocationContext call, EndpointFilterDelegate next)
    {
        var http = call.HttpContext;
        var response = http.Response;
        response.Headers.CacheControl = "private, no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        try { return await next(call); }
        catch (Exception ex) when (http.RequestAborted.IsCancellationRequested &&
            ex is OperationCanceledException or IOException) { return Results.Empty; }
        catch (Exception ex)
        {
            var problem = ex switch
            {
                CompletionError known => known,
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
                http.RequestServices.GetRequiredService<ILogger<CompletionHandler>>()
                    .LogWarning("Completion request failed ({Reason}, HTTP {Status})", ex.GetType().Name, problem.Status);
            if (!response.HasStarted)
            {
                if (problem.Status == 429) response.Headers.RetryAfter = "3";
                if (problem.Status == 401) response.Headers.WWWAuthenticate = "Bearer";
                return Results.Json(problem.Body, statusCode: problem.Status);
            }
            if (!http.RequestAborted.IsCancellationRequested && response.ContentType?.StartsWith("text/event-stream") == true)
            {
                try { await CompletionStream.ErrorAsync(response, problem, http.RequestAborted); }
                catch (Exception closed) when (closed is OperationCanceledException or IOException) { }
            }
            return Results.Empty;
        }
    }
}
