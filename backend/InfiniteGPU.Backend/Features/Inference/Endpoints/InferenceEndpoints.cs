using System.Security.Claims;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Inference.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Models;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Inference.Endpoints;

public static class InferenceEndpoints
{
    private const string Policy = "inference";

    public static IServiceCollection AddInference(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetRequiredSection("Inference");
        services.AddOptions<InferenceOptions>().Bind(section).ValidateDataAnnotations().ValidateOnStart();
        services.AddScoped<ApiKeyAuthenticationService>();
        services.AddScoped<InferenceHandler>();
        services.AddScoped<IInferenceStore, InferenceStore>();
        services.AddSingleton<InferenceSignals>();
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, InferenceAuthentication>(
            InferenceAuthentication.Name, _ => { });
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddConcurrencyLimiter(Policy, limit =>
            {
                limit.PermitLimit = section.GetValue<int>(nameof(InferenceOptions.MaxConcurrentRequests));
                limit.QueueLimit = 0;
            });
        });
        return services;
    }

    public static void MapInferenceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var config = endpoints.ServiceProvider.GetRequiredService<IOptions<InferenceOptions>>().Value;
        var group = endpoints.MapGroup("/api/inference").WithTags("Inference")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = InferenceAuthentication.Name })
            .RequireRateLimiting(Policy).WithMetadata(new RequestSizeLimitAttribute(config.MaxBodyMiB * 1048576L))
            .AddEndpointFilter(TranslateAsync);
        group.MapPost("/tasks/{taskId:guid}", SubmitInferenceAsync).WithName("SubmitInference");
        group.MapPost("/tasks/{taskId:guid}/batch", SubmitInferenceBatchAsync).WithName("SubmitInferenceBatch");
        group.MapPost("/tasks/{taskId:guid}/input-url", CreateInputAsync).WithName("CreateInferenceInput");
        group.MapGet("/subtasks/{subtaskId:guid}", GetInferenceSubtaskAsync).WithName("GetInferenceSubtask");
    }

    private static async ValueTask<object?> TranslateAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var response = context.HttpContext.Response;
        response.Headers.CacheControl = "private, no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        try { return await next(context); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (InvalidRequest e) { return Results.BadRequest(new { error = e.Message }); }
        catch (ArgumentException) { return Results.BadRequest(new { error = "An input is missing or invalid." }); }
        catch (InconsistentReplay) { return Results.Conflict(new { error = "The requestId is already in use for different inputs." }); }
        catch (InsufficientBalance)
        {
            return Results.Json(new { error = "Task inactive or insufficient balance." }, statusCode: 402);
        }
        catch (QueueFull)
        {
            response.Headers.RetryAfter = "15";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        catch (Azure.RequestFailedException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    private static int WaitSeconds(HttpContext context, InferenceOptions settings)
    {
        foreach (var value in context.Request.Headers["Prefer"].ToString().Split(',', StringSplitOptions.TrimEntries))
        {
            if (value.Equals("respond-async", StringComparison.OrdinalIgnoreCase)) return 0;
            if (value.StartsWith("wait=", StringComparison.OrdinalIgnoreCase))
                return int.TryParse(value.AsSpan(5), out var seconds) && seconds >= 0
                    ? Math.Min(settings.MaxWaitSeconds, seconds) : throw new InvalidRequest("Invalid wait duration.");
        }
        return settings.MaxWaitSeconds;
    }

    private static async Task<IResult> SubmitInferenceAsync(Guid taskId, HttpContext context,
        InferenceHandler handler, IOptions<InferenceOptions> settings, [FromBody] SubmitInferenceRequest request, CancellationToken ct)
    {
        var job = new Submit(Owner(context), taskId, request.RequestId, false, [request], WaitSeconds(context, settings.Value));
        var result = await handler.SubmitAsync(job, ct);
        var item = result.Items.Single();
        context.Response.Headers.Location = $"/api/inference/subtasks/{item.Id:D}";
        return Results.Ok(item);
    }

    private static async Task<IResult> SubmitInferenceBatchAsync(Guid taskId, HttpContext context,
        InferenceHandler handler, IOptions<InferenceOptions> settings, [FromBody] SubmitInferenceBatchRequest request,
        CancellationToken ct)
    {
        var job = new Submit(Owner(context), taskId, request.RequestId, true, request.Items, WaitSeconds(context, settings.Value));
        return Results.Ok(await handler.SubmitAsync(job, ct));
    }

    private static async Task<IResult> GetInferenceSubtaskAsync(Guid subtaskId, HttpContext context,
        InferenceHandler handler, CancellationToken ct) =>
        Results.Ok(await handler.GetAsync(Owner(context), subtaskId, ct));

    private sealed record InputRequest(string TensorName, string FileExtension);
    private static async Task<IResult> CreateInputAsync(Guid taskId, HttpContext context, InferenceHandler handler,
        [FromBody] InputRequest request, CancellationToken ct) =>
        Results.Ok(await handler.InputAsync(Owner(context), taskId, request.TensorName, request.FileExtension, ct));

    private static string Owner(HttpContext context) => context.User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new UnauthorizedAccessException();
}
