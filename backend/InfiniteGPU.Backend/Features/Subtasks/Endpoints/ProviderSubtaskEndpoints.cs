using System.Security.Claims;
using FluentValidation;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Subtasks.Commands;
using InfiniteGPU.Backend.Features.Subtasks.Handlers;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using InfiniteGPU.Backend.Shared.Services;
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
