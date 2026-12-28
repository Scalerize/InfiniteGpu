using System.Security.Claims;
using FluentValidation;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.SignalR;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Tasks.Handlers;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace InfiniteGPU.Backend.Features.Tasks.Endpoints;

public static partial class TaskEndpoints
{
    private static void MapRegionEndpoints(RouteGroupBuilder group)
    {
        group.MapPost("/region-quote", QuoteRegionAsync).Produces<RegionQuoteDto>()
            .AddEndpointFilter(ObserveRegion("QuoteRegion"));
        group.MapPost("/region", SubmitRegionAsync).Produces<TaskDto>(201)
            .AddEndpointFilter(ObserveRegion("SubmitRegion"));
        group.MapPost("/region-close", CloseRegionAsync).Produces(204)
            .AddEndpointFilter(ObserveRegion("CloseRegion"));
    }

    private static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> ObserveRegion(
        string operation) => async (call, next) =>
    {
        var http = call.HttpContext;
        http.Response.Headers.CacheControl = "private, no-store";
        var telemetry = new RequestTelemetry(http.RequestServices.GetRequiredService<ILogger<RegionStore>>(), operation);
        int? status = 500;
        try
        {
            var result = await next(call);
            status = RequestTelemetry.Status(result, http.Response);
            return result;
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            status = null;
            throw;
        }
        finally { telemetry.Complete(status); }
    };

    private static async Task<Results<Ok<RegionQuoteDto>, UnauthorizedHttpResult, JsonHttpResult<TaskError>>>
        QuoteRegionAsync(ClaimsPrincipal principal, RunContext run,
        [FromServices] RegionStore store, [FromBody] RegionQuoteRequest request, CancellationToken ct)
    {
        var owner = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(owner)) return TypedResults.Unauthorized();
        try { return TypedResults.Ok(await store.QuoteAsync(owner, run, request, ct)); }
        catch (AdmissionException error) { return TypedResults.Json(new TaskError(error.Message), statusCode: error.Status); }
    }

    private static async Task<Results<Created<TaskDto>, UnauthorizedHttpResult, ValidationProblem,
        BadRequest<TaskError>, StatusCodeHttpResult, JsonHttpResult<TaskError>>>
        SubmitRegionAsync(ClaimsPrincipal principal, RunContext run,
        [FromServices] RegionStore store, [FromServices] CreateTaskCommandHandler handler,
        [FromServices] IValidator<CreateTaskCommand> validator, [FromBody] RegionSubmission<CreateTaskRequest> request,
        CancellationToken ct)
    {
        var owner = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(owner)) return TypedResults.Unauthorized();
        if (run.KeyId.HasValue) return TypedResults.StatusCode(403);
        var task = request.Task;
        if (!IsRegion(task)) return TypedResults.BadRequest(new TaskError("Expected one ONNX region with named NumPy tensors."));
        if (request.Workload is not { Sources: { } sources, InputSha256.Length: 64 } hint ||
            !hint.InputSha256.All(char.IsAsciiHexDigit) || !sources.Valid(task.Inference!.Bindings.Count))
            return TypedResults.Json(new TaskError("Region source digests are required."), statusCode: 422);
        run.Region = await store.GrantAsync(owner, run, request.QuoteId, request.Sequence, request.MaxOutputBytes, hint, ct);
        if (run.Region == null)
            return TypedResults.Json(new TaskError("Invalid or expired region session."), statusCode: 409);
        if (!RegionWorkload.AllowsPhase(run.Region.Unit.TrainingPhases, hint.Phase, request.Sequence) ||
            hint.Operations <= 0 || hint.TensorBytes <= 0 || hint.Steps is < 1 or > 4096 ||
            !hint.Arithmetic.Fits(hint.Operations) ||
            hint.Reuse != null && (request.Sequence <= 1 ||
                hint.Reuse.PreviousTaskId == task.TaskId || !hint.Reuse.Valid(task.Inference.Bindings.Count)) ||
            hint.PortableProfile != null && (hint.PortableProfile != WorkerEngineProfileDto.PortableRegionProfile ||
                !hint.FitsPortableRegion()))
            return TypedResults.Json(new TaskError("Invalid workload for this region quote."), statusCode: 422);
        return await CreateTaskAsync(principal, run, handler, validator, task, ct);
    }

    private static bool IsRegion(CreateTaskRequest task)
    {
        if (task.Type != TaskType.Inference || task.FillBindingsViaApi || task.Training != null ||
            task.Partitioning != null || task.Resources?.OnnxPackage != null || task.Resources?.KernelProfile?.Work != null ||
            task.OptimizerModelUrl != null || task.CheckpointUrl != null || task.EvalModelUrl != null ||
            task.InitialSubtaskId is not Guid work || work == Guid.Empty || task.TaskId == Guid.Empty ||
            !ArtifactReference.IsFor(task.ModelUrl, task.TaskId, work, TaskUploadFileType.Model, "model", "onnx") ||
            task.Inference is not { Bindings.Count: <= RegionSourceDigests.MaximumPorts,
                Outputs.Count: > 0 and <= RegionSourceDigests.MaximumPorts } inference)
            return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in inference.Bindings)
            if (binding is not { PayloadType: InferencePayloadType.Binary, Payload: null } ||
                !ArtifactReference.ValidName(binding.TensorName) || !names.Add(binding.TensorName) ||
                !ArtifactReference.IsFor(binding.FileUrl, task.TaskId, work, TaskUploadFileType.Input, binding.TensorName, "npy"))
                return false;
        names.Clear();
        return inference.Outputs.All(binding => binding is { PayloadType: InferencePayloadType.Binary, FileFormat: "npy" }
            && ArtifactReference.ValidName(binding.TensorName) && names.Add(binding.TensorName));
    }

    private static async Task<Results<NoContent, UnauthorizedHttpResult, StatusCodeHttpResult, BadRequest, NotFound>>
        CloseRegionAsync(ClaimsPrincipal principal, RunContext run,
        [FromServices] IHubContext<TaskHub, ITaskHubClient> hub,
        [FromServices] DispatchStore store, [FromBody] RegionCloseRequest request, CancellationToken ct)
    {
        var owner = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(owner)) return TypedResults.Unauthorized();
        if (run.KeyId.HasValue) return TypedResults.StatusCode(403);
        if (!Guid.TryParseExact(request.QuoteId, "N", out var id)) return TypedResults.BadRequest();
        if (await store.CloseRegionAsync(owner, run.Target, id, ct) == null) return TypedResults.NotFound();
        // The reservation is already closed. Never wait indefinitely for a desktop
        // that disconnected. Each worker also enforces its own idle and absolute timers.
        var targets = LiveWorkers.ReleaseRegion(owner, id, DateTimeOffset.UtcNow);
        if (targets.Count != 0)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await Parallel.ForEachAsync(targets, new ParallelOptions
                {
                    CancellationToken = timeout.Token, MaxDegreeOfParallelism = 8
                }, async (target, token) =>
                {
                    try
                    {
                        await hub.Clients.Client(target.Connection).OnRegionReleased(target.Grant).WaitAsync(token);
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or HubException or
                        InvalidOperationException or System.Net.WebSockets.WebSocketException) { }
                });
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
        return TypedResults.NoContent();
    }
}
