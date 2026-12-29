using System.Security.Claims;
using FluentValidation;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Subtasks.Commands;
using InfiniteGPU.Backend.Features.Subtasks.Handlers;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Subtasks.Endpoints;

public static class ProviderSubtaskEndpoints
{
    public static void MapProviderSubtaskEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/subtasks")
            .WithTags("Provider Subtasks")
            .RequireAuthorization();

        var limits = endpoints.ServiceProvider.GetRequiredService<IOptions<DispatchOptions>>().Value;
        group.MapGet("/available", GetAvailableSubtasksAsync).WithName("GetAvailableSubtasks");
        group.MapGet("/device", GetDeviceSubtasksAsync).WithName("GetDeviceSubtasks");
        group.MapPut("/devices", RememberDeviceAsync);
        group.MapGet("/devices", DevicesAsync).WithName("GetProviderDevices");
        group.MapGet("/history", HistoryAsync).WithName("GetProviderHistory");
        group.MapPost("/{id:guid}/complete", CompleteSubtaskAsync)
            .WithName("CompleteSubtask")
            // ResultsJson is itself escaped inside the legacy HTTP envelope.
            .WithMetadata(new RequestSizeLimitAttribute(6L * limits.MaxResultBytes + 512));
        group.MapPost("/{id:guid}/environment", UpdateExecutionEnvironmentAsync)
            .WithName("UpdateSubtaskExecutionEnvironment")
            .WithMetadata(new RequestSizeLimitAttribute(8192));
    }

    private static async Task<IResult> GetAvailableSubtasksAsync(
        [FromQuery] DateTime? cursorUtc, [FromQuery] Guid? cursorId, [FromQuery] int? take,
        ClaimsPrincipal principal, GetAvailableSubtasksQueryHandler handler, CancellationToken ct)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
        if (InvalidPage(cursorUtc, cursorId, take)) return Results.BadRequest("Invalid page.");

        return Results.Ok(await handler.Handle(new GetAvailableSubtasksQuery(userId), ct, cursorUtc, cursorId, take));
    }

    private static async Task<IResult> GetDeviceSubtasksAsync(
        [FromQuery] string? identifier, [FromQuery] DateTime? cursorUtc, [FromQuery] Guid? cursorId, [FromQuery] int? take,
        ClaimsPrincipal principal, GetDeviceSubtasksQueryHandler handler, CancellationToken ct)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(identifier) || identifier.Length > 128)
            return Results.BadRequest("A valid device identifier is required.");
        if (InvalidPage(cursorUtc, cursorId, take)) return Results.BadRequest("Invalid page.");

        return Results.Ok(await handler.Handle(new GetDeviceSubtasksQuery(userId, identifier), ct, cursorUtc, cursorId, take));
    }

    private sealed record DeviceRequest(string Identifier, DeviceOperatingSystem? OperatingSystem);

    private static async Task<Results<NoContent, UnauthorizedHttpResult, BadRequest>> RememberDeviceAsync(
        [FromBody] DeviceRequest request, ClaimsPrincipal principal, WorkerRegistry registry, CancellationToken ct)
    {
        var owner = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(owner)) return TypedResults.Unauthorized();
        if (string.IsNullOrWhiteSpace(request.Identifier) || request.Identifier.Length > 128 ||
            request.OperatingSystem is not { } os || !Enum.IsDefined(os)) return TypedResults.BadRequest();
        if (!await registry.RememberDeviceAsync(owner, request.Identifier.Trim(), os, ct))
            return TypedResults.Unauthorized();
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<ProviderDevicesPage>, UnauthorizedHttpResult, BadRequest>> DevicesAsync(
        [FromQuery] string? identifier, [FromQuery] Guid? after, ClaimsPrincipal principal,
        ProviderDashboardHandler handler, CancellationToken ct)
    {
        var owner = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(owner)) return TypedResults.Unauthorized();
        if (identifier?.Length > 128 || after == Guid.Empty) return TypedResults.BadRequest();
        return TypedResults.Ok(await handler.DevicesAsync(owner, identifier, after, ct));
    }

    private static async Task<Results<Ok<IReadOnlyList<ProviderHistoryItem>>, UnauthorizedHttpResult, BadRequest>> HistoryAsync(
        [FromQuery] Guid? deviceId, [FromQuery] bool? personal,
        [FromQuery] DateTime? cursorUtc, [FromQuery] Guid? cursorId, [FromQuery] int? take,
        ClaimsPrincipal principal, ProviderDashboardHandler handler, CancellationToken ct)
    {
        var owner = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(owner)) return TypedResults.Unauthorized();
        if (deviceId == Guid.Empty || InvalidPage(cursorUtc, cursorId, take)) return TypedResults.BadRequest();
        return TypedResults.Ok(await handler.HistoryAsync(owner, deviceId, personal, cursorUtc, cursorId, take, ct));
    }

    private static bool InvalidPage(DateTime? date, Guid? id, int? take) =>
        date.HasValue != id.HasValue || id == Guid.Empty || take is <= 0;

    private static async Task<IResult> CompleteSubtaskAsync(
        Guid id, ClaimsPrincipal principal, CompleteSubtaskCommandHandler handler,
        IValidator<CompleteSubtaskCommand> validator, [FromBody] CompleteSubtaskRequest request, CancellationToken ct)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
        if (request.DeviceId == Guid.Empty) return Results.BadRequest("Device identifier is required.");

        var command = new CompleteSubtaskCommand(id, userId, request.ResultsJson);
        var validation = await validator.ValidateAsync(command, ct);
        if (!validation.IsValid) return Results.ValidationProblem(validation.ToDictionary());

        try
        {
            var result = await handler.Handle(command, request.DeviceId, ct);
            return result is null ? Results.Conflict("The result could not be accepted.") : Results.Ok(result);
        }
        catch (ArtifactStorageUnavailableException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: ex.Message);
        }
    }

    private static async Task<IResult> UpdateExecutionEnvironmentAsync(
        Guid id, ClaimsPrincipal principal, TaskAssignmentService assignments,
        IValidator<UpdateExecutionEnvironmentCommand> validator, [FromBody] UpdateExecutionEnvironmentRequest request,
        CancellationToken ct)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
        var lease = new WorkerLease(id, request.LeaseId, request.DeviceId, userId);
        if (!lease.IsValid) return Results.BadRequest("A device and lease are required.");

        var update = new ExecutionEnvironmentUpdate
        {
            OnnxModelReady = request.OnnxModelReady,
            WebGpuPreferred = request.WebGpuPreferred,
            BackendType = request.BackendType,
            WorkerType = request.WorkerType,
            AdditionalMetadata = request.Metadata
        };
        var validation = await validator.ValidateAsync(new UpdateExecutionEnvironmentCommand(id, userId, update), ct);
        if (!validation.IsValid) return Results.ValidationProblem(validation.ToDictionary());

        var result = await assignments.UpdateEnvironmentAsync(lease, update, ct);
        return result is null
            ? Results.Conflict("The worker could not update this subtask.")
            : Results.Ok(SubtaskMapping.CreateDto(result.Subtask));
    }

    private sealed record CompleteSubtaskRequest(string ResultsJson, Guid DeviceId);

    private sealed record UpdateExecutionEnvironmentRequest(
        Guid DeviceId, Guid LeaseId, bool? OnnxModelReady, bool? WebGpuPreferred,
        string? BackendType, string? WorkerType, IDictionary<string, object?>? Metadata);
}
