using System.Security.Claims;
using InfiniteGPU.Backend.Features.Dispatch.Web;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Web;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Endpoints;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.Mvc;

namespace InfiniteGPU.Backend.Features.Language.Web;

public static class LanguageEndpoints
{
    public static IServiceCollection AddLanguage(this IServiceCollection services, IConfiguration config)
    {
        var batch = config.GetValue<int>("Dispatch:BatchSize");
        services.AddOptions<LanguageOptions>().Bind(config.GetRequiredSection("Language"))
            .Bind(config.GetSection("TaskLimits:Language")).ValidateDataAnnotations()
            .Validate(v => v.MaxWorkers <= batch && v.OfferLimit >= v.MaxWorkers && v.StartupSeconds >= v.ConnectSeconds,
                "Invalid language worker or startup limits.").ValidateOnStart();
        services.AddSingleton<HubClient>();
        services.AddSingleton<ModelCatalog>();
        services.AddSingleton<RecentRoutes>();
        services.AddSingleton<RelayQuota>();
        services.AddScoped<AdapterStorage>();
        services.AddScoped<LanguageStore>();
        services.AddScoped<LanguageTaskHandler>();
        services.AddSingleton<ExecutionBroker>();
        services.AddHostedService(sp => sp.GetRequiredService<ExecutionBroker>());
        return services;
    }

    public static void MapLanguageEndpoints(this IEndpointRouteBuilder builder)
    {
        foreach (var (prefix, target) in DesktopRunRoutes.Targets)
        {
            var destination = builder.MapDesktopRuns($"/api/{prefix}/tasks/language", target).WithTags("Language");
            destination.MapPost("/", SubmitAsync);
            destination.MapPost("/plan", PreviewAsync);
        }

        var group = builder.MapGroup("/api/tasks/language").WithTags("Language");
        group.MapPost("/", SubmitAsync).RequireAuthorization();
        group.MapPost("/plan", PreviewAsync).RequireAuthorization();
        group.MapPost("/lease", LeaseAsync).RequireAuthorization();
        // The native child receives an ephemeral, slot-scoped ticket, never the account JWT.
        group.MapGet("/session", SessionAsync).ExcludeFromDescription();
        group.MapGet("/link/{slot:int}", LinkAsync).ExcludeFromDescription();
        group.MapGet("/link/activation", ActivationEndpoint.ConnectAsync).ExcludeFromDescription();
    }

    private static Task SessionAsync(HttpContext context, ExecutionBroker broker) => broker.AcceptAsync(context, null);
    private static Task LinkAsync(HttpContext context, ExecutionBroker broker, int slot) => broker.AcceptAsync(context, slot);

    internal static Task<IResult> PreviewAsync([FromBody] LanguageTaskRequest request, ClaimsPrincipal principal,
        LanguageTaskHandler handler, CancellationToken ct) =>
        TranslateAsync(principal, async user => TypedResults.Ok(await handler.PreviewAsync(request, user, ct)), ct);

    internal static Task<IResult> SubmitAsync([FromBody] LanguageTaskRequest request, ClaimsPrincipal principal,
        LanguageTaskHandler handler, RunContext run, CancellationToken ct) =>
        TranslateAsync(principal, async user =>
        {
            if (run.KeyId.HasValue && request.Type == TaskType.Train && request.MaxTrainingSteps == null)
                throw new ArgumentException("Request a training quote and supply maxTrainingSteps.");
            var task = await handler.CreateAsync(request, user, ct);
            return TaskEndpoints.CreatedTask(task, run);
        }, ct);

    private static Task<IResult> LeaseAsync([FromBody] LanguageTicketRequest request, ClaimsPrincipal principal,
        HttpContext context, ExecutionBroker broker, LanguageStore store, CancellationToken ct) =>
        TranslateAsync(principal, async user =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.Ok(await broker.JoinAsync(store, user, request, ct));
        }, ct);

    private static async Task<IResult> TranslateAsync(ClaimsPrincipal principal, Func<string, Task<IResult>> run, CancellationToken ct)
    {
        var user = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(user)) return Results.Unauthorized();
        try { return await run(user); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        catch (AdmissionException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.Status); }
        catch (InsufficientFundsException) { return Results.Json(new { error = "Insufficient balance." }, statusCode: 402); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Azure.RequestFailedException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        catch (NotSupportedException) { return Results.UnprocessableEntity(new { error = "Use a supported public dense decoder with SafeTensors weights and tokenizer.json." }); }
        catch (HttpRequestException) { return Results.UnprocessableEntity(new { error = "The public model or its revision could not be loaded." }); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Insufficient memory", StringComparison.Ordinal))
        { return Results.Conflict(new { error = "No feasible placement for the requested workers and context." }); }
        catch (InvalidOperationException) { return Results.Conflict(new { error = "Task conflict or full cluster." }); }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or OverflowException or KeyNotFoundException)
        { return Results.BadRequest(new { error = "Invalid model, context or adapter metadata." }); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.StatusCode(504); }
    }
}
