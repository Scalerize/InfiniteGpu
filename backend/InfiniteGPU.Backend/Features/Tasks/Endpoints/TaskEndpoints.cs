using System.Security.Claims;
using FluentValidation;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Web;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Handlers;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Contracts.Models;
using TaskStatusEnum = InfiniteGPU.Contracts.Models.TaskStatus;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.HttpResults;
using InfiniteGPU.Backend.Shared.Services;

namespace InfiniteGPU.Backend.Features.Tasks.Endpoints;

public static class TaskEndpoints
{
    public static IServiceCollection AddTaskHandlers(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddScoped<ITaskHistory, TaskReadStore>();
        services.AddScoped<ITaskResultStore, TaskResultStore>();
        services.AddScoped<TaskResultQuery>();
        services.AddScoped<TaskResultDownload>();
        AdapterExport.Register(services);
        services.AddScoped<ITaskAdapterExport>(p => p.GetRequiredService<AdapterExport>());
        services.AddScoped<CreateTaskCommandHandler>();
        services.AddScoped<GenerateTaskUploadUrlCommandHandler>();
        services.AddScoped<CancelTaskCommandHandler>();
        return services;
    }

    public static void MapTaskEndpoints(this IEndpointRouteBuilder endpoints)
    {
        foreach (var (prefix, target) in DesktopRunRoutes.Targets)
        {
            var destination = endpoints.MapDesktopRuns($"/api/{prefix}/tasks", target).WithTags("Tasks");
            destination.MapPost("/create", CreateTaskAsync);
            destination.MapPost("/upload-url", GenerateTaskUploadUrlAsync);
        }

        var group = endpoints.MapGroup("/api/tasks")
            .WithTags("Tasks")
            .RequireAuthorization();

        group.MapPost("/create", CreateTaskAsync)
            .WithName("CreateTask")
            .RequireAuthorization();

        group.MapPost("/upload-url", GenerateTaskUploadUrlAsync)
            .WithName("GenerateTaskUploadUrl")
            .RequireAuthorization();
        group.MapGet("/artifact", DownloadArtifactAsync)
            .WithName("DownloadTaskArtifact")
            .RequireAuthorization();

        group.MapPost("/{id:guid}/execution-plan", SubmitExecutionPlanAsync)
            .WithName("SubmitExecutionPlan")
            .RequireAuthorization();

        group.MapGet("/my-tasks", GetMyTasksAsync)
            .WithName("GetMyTasks");

        group.MapGet("/my-tasks/summary", GetRequestTotalsAsync)
            .WithName("GetRequestTotals");

        group.MapGet("/{id:guid}", GetTaskByIdAsync)
            .WithName("GetTaskById");

        group.MapGet("/{id:guid}/results", GetTaskResultsAsync)
            .WithName("GetTaskResults").Produces<TaskResultFileDto[]>();
        group.MapGet("/{id:guid}/results/{index:int:min(0)}", DownloadTaskResultAsync)
            .WithName("DownloadTaskResult");

        group.MapGet("/{id:guid}/subtasks", GetTaskSubtasksAsync)
            .WithName("GetTaskSubtasks");

        group.MapGet("/{id:guid}/subtasks/{workId:guid}", GetSubtaskAsync)
            .WithName("GetTaskSubtask");

        group.MapGet("/requestor-intake", GetRequestorIntakeAsync)
            .WithName("GetRequestorIntake");

        group.MapPost("/{id:guid}/cancel", CancelTaskAsync)
            .WithName("CancelTask")
            .RequireAuthorization();
    }

    private static async Task<Results<Ok<RequestTotalsDto>, UnauthorizedHttpResult>> GetRequestTotalsAsync(
        ClaimsPrincipal principal, ITaskHistory history, CancellationToken ct)
    {
        var owner = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(owner)) return TypedResults.Unauthorized();
        var totals = await history.TotalsAsync(owner, ct);
        return totals == null ? TypedResults.Unauthorized() : TypedResults.Ok(totals);
    }

    private static async Task<IResult> CreateTaskAsync(
        ClaimsPrincipal principal,
        CreateTaskCommandHandler handler,
        IValidator<CreateTaskCommand> validator,
        [FromBody] CreateTaskRequest request,
        CancellationToken cancellationToken)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        var command = new CreateTaskCommand(
            userId,
            request.TaskId,
            request.Name,
            request.ModelUrl,
            request.OptimizerModelUrl,
            request.CheckpointUrl,
            request.EvalModelUrl,
            request.Type,
            request.FillBindingsViaApi,
            request.InitialSubtaskId,
            request.Inference,
            request.Training,
            request.Resources,
            request.Partitioning);

        var validationResult = await validator.ValidateAsync(command, cancellationToken);
        if (!validationResult.IsValid)
        {
            var errors = validationResult.Errors
                .Select(e => new ValidationError(e.PropertyName, e.ErrorMessage));
            return Results.ValidationProblem(errors.ToDictionary());
        }

        try
        {
            var task = await handler.Handle(command, cancellationToken);
            return Results.Created($"/api/tasks/{task.Id}", task);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Azure.RequestFailedException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        catch (AdmissionException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.Status); }
        catch (SubmissionConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        catch (InsufficientFundsException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: 402);
        }
    }

    private static async Task<IResult> GenerateTaskUploadUrlAsync(
        ClaimsPrincipal principal,
        GenerateTaskUploadUrlCommandHandler handler,
        [FromBody] GenerateTaskUploadUrlRequest request,
        CancellationToken cancellationToken)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        if (request.TaskId == Guid.Empty)
        {
            return Results.BadRequest("TaskId is required.");
        }

        if (request.SubtaskId == Guid.Empty)
        {
            return Results.BadRequest("SubtaskId is required.");
        }

        if (request.FileType != TaskUploadFileType.Model)
        {
            if (string.IsNullOrWhiteSpace(request.InputName))
            {
                return Results.BadRequest("InputName is required for non-model uploads.");
            }

            if (string.IsNullOrWhiteSpace(request.FileExtension))
            {
                return Results.BadRequest("FileExtension is required for non-model uploads.");
            }
        }

        var command = new GenerateTaskUploadUrlCommand(
            userId,
            request.TaskId,
            request.SubtaskId,
            request.FileType,
            request.InputName,
            request.FileExtension);

        TaskUploadUrlResult uploadResult;
        try { uploadResult = await handler.Handle(command, cancellationToken); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Azure.RequestFailedException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }

        return Results.Ok(new TaskUploadUrlResponse(
            uploadResult.BlobUri,
            uploadResult.UploadUri,
            uploadResult.ExpiresAtUtc));
    }

    private static async Task<IResult> DownloadArtifactAsync(
        HttpContext context, ClaimsPrincipal principal, ITaskUploadUrlService uploads, [FromQuery] Guid taskId, [FromQuery] Guid subtaskId,
        [FromQuery] TaskUploadFileType fileType, [FromQuery] string inputName, [FromQuery] string fileExtension,
        CancellationToken cancellationToken)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
        try
        {
            var readUri = await uploads.GenerateReadUrlAsync(userId, taskId, subtaskId, fileType, inputName, fileExtension, cancellationToken);
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (context.Request.Headers.Accept.Contains("application/json"))
                return Results.Ok(new { downloadUrl = readUri.AbsoluteUri });
            return Results.Redirect(readUri.AbsoluteUri);
        }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    }

    private static async Task<IResult> SubmitExecutionPlanAsync(
        Guid id,
        ClaimsPrincipal principal,
        IExecutionPlanService executionPlans,
        [FromBody] ExecutionPlanSubmissionDto submission,
        CancellationToken cancellationToken)
    {
        var providerId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(providerId)) return Results.Unauthorized();
        if (submission.TaskId != id) return Results.BadRequest(new { error = "Route and payload task IDs differ." });
        try
        {
            var plan = await executionPlans.SubmitAsync(providerId, submission, cancellationToken);
            return Results.Ok(plan);
        }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
    }

    private static async Task<IResult> GetMyTasksAsync(ClaimsPrincipal principal, ITaskHistory history,
        [FromQuery] TaskStatusEnum? status, [FromQuery] int? skip, [FromQuery] int? take, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return Results.Unauthorized();
        if (HistoryPage.Parse(skip, take) is not { } page || status.HasValue && !Enum.IsDefined(status.Value))
            return Results.BadRequest();
        return Results.Ok(await history.ListAsync(new RequestHistory(owner, status, page), ct));
    }

    private static async Task<IResult> GetTaskByIdAsync(Guid id, ClaimsPrincipal principal, ITaskHistory history, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return Results.Unauthorized();
        var task = await history.FindAsync(owner, id, ct);
        return task == null ? Results.NotFound() : Results.Ok(task);
    }

    private static async Task<IResult> GetTaskResultsAsync(Guid id, HttpContext context,
        ClaimsPrincipal principal, TaskResultQuery query, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "private, no-store";
        try
        {
            var files = await query.ReadAsync(owner, id, ct);
            return files.Length == 0 ? Results.NotFound() : Results.Ok(files);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
        {
            return Results.Conflict(new { error = "Task results could not be verified." });
        }
    }

    private static async Task<IResult> DownloadTaskResultAsync(Guid id, int index, HttpContext context,
        ClaimsPrincipal principal, TaskResultDownload query, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "private, no-store";
        var response = context.Response;
        response.ContentType = "application/octet-stream";
        response.Headers.ContentDisposition = "attachment; filename=\"adapter.safetensors\"";
        response.Headers.XContentTypeOptions = "nosniff";
        try
        {
            if (await query.WriteAsync(owner, id, index, response.Body, ct)) return Results.Empty;
            response.Headers.Remove("Content-Disposition");
            return Results.NotFound();
        }
        catch (Exception ex) when (ex is KeyNotFoundException or IOException or InvalidDataException or
            System.Text.Json.JsonException or HttpRequestException or Azure.RequestFailedException or OperationCanceledException)
        {
            // Never append an error document or a success trailer to a partial checkpoint.
            if (response.HasStarted || ct.IsCancellationRequested)
            {
                context.Abort();
                return Results.Empty;
            }
            response.Headers.Remove("Content-Disposition");
            return ex switch
            {
                KeyNotFoundException => Results.NotFound(),
                InvalidDataException or System.Text.Json.JsonException => Results.Conflict(),
                _ => Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
            };
        }
    }

    private static async Task<IResult> GetTaskSubtasksAsync(Guid id, ClaimsPrincipal principal, ITaskHistory history,
        [FromQuery] int? skip, [FromQuery] int? take, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return Results.Unauthorized();
        if (HistoryPage.Parse(skip, take) is not { } page) return Results.BadRequest();
        return Results.Ok(await history.ListWorkAsync(new WorkHistory(owner, id, page), ct));
    }

    private static async Task<IResult> GetSubtaskAsync(Guid id, Guid workId, ClaimsPrincipal principal, ITaskHistory history,
        [FromQuery] int? skip, [FromQuery] int? take, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner) return Results.Unauthorized();
        if (HistoryPage.Parse(skip, take) is not { } page) return Results.BadRequest();
        var work = await history.FindWorkAsync(new WorkDetails(owner, id, workId, page), ct);
        return work == null ? Results.NotFound() : Results.Ok(work);
    }

    private static async Task<IResult> GetRequestorIntakeAsync(ClaimsPrincipal principal, ITaskHistory history, CancellationToken ct)
    {
        if (principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 }) return Results.Unauthorized();
        return Results.Ok(await history.IntakeAsync(ct));
    }

    private static async Task<IResult> CancelTaskAsync(
        Guid id,
        ClaimsPrincipal principal,
        CancelTaskCommandHandler handler,
        CancellationToken cancellationToken)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        var command = new Commands.CancelTaskCommand(id, userId);
        var result = await handler.Handle(command, cancellationToken);

        if (!result)
        {
            return Results.NotFound(new { error = "Task not found or cannot be cancelled." });
        }

        return Results.Ok(new { cancelled = true });
    }

    private readonly record struct TaskUploadUrlResponse(
        string BlobUri,
        string UploadUri,
        DateTimeOffset ExpiresAtUtc);

    private readonly record struct GenerateTaskUploadUrlRequest(
        Guid TaskId,
        Guid SubtaskId,
        string InputName,
        string FileExtension,
        TaskUploadFileType FileType = TaskUploadFileType.Model);

    private readonly record struct CreateTaskRequest(
        Guid TaskId,
        string? Name,
        TaskType Type,
        string ModelUrl,
        string? OptimizerModelUrl,
        string? CheckpointUrl,
        string? EvalModelUrl,
        bool FillBindingsViaApi,
        Guid? InitialSubtaskId,
        CreateTaskCommand.InferenceParameters? Inference,
        CreateTaskCommand.TrainingParameters? Training,
        TaskResourceRequirementsDto? Resources,
        PartitioningOptionsDto? Partitioning);

    private readonly record struct ValidationError(string Property, string Message);

    private static Dictionary<string, string[]> ToDictionary(this IEnumerable<ValidationError> errors)
        => errors
            .GroupBy(e => e.Property, e => e.Message)
            .ToDictionary(
                group => group.Key,
                group => group.ToArray());
}

