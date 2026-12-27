using System.Security.Claims;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Web;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Shared.Hubs;

[Authorize]
public sealed class TaskHub(
    AppDbContext db,
    WorkerRegistry registry,
    TaskAssignmentService assignmentService,
    ILogger<TaskHub> logger,
    ActivationBroker activations) : Hub<ITaskHubClient>, ITaskHub
{
    private static readonly object WorkerKey = new();
    private static readonly object LastCapacityReport = new();
    public const string ProvidersGroupName = "Providers";
    public static string UserGroupName(string userId) => $"User_{userId}";
    public static string ProviderGroupName(string userId) => $"Provider_{userId}";
    public static string TaskGroupName(Guid taskId) => $"Task_{taskId}";

    private string UserId => Context.User?.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } id
        ? id : throw new HubException("Authentication required.");

    private WorkerConnection Worker =>
        Context.Items.TryGetValue(WorkerKey, out var item) && item is WorkerConnection worker &&
        worker.ProviderId == UserId && worker.ConnectionId == Context.ConnectionId && LiveWorkers.IsCurrent(worker)
            ? worker : throw new HubException("An active worker connection is required.");

    private WorkerLease RequireLease(Guid subtaskId, Guid? id)
    {
        if (id is null || id.Value == Guid.Empty || subtaskId == Guid.Empty)
            throw new HubException("An execution lease is required.");
        var worker = Worker;
        return new WorkerLease(subtaskId, id.Value, worker.Id, worker.ProviderId, worker.ConnectionId);
    }

    public override async Task OnConnectedAsync()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, UserGroupName(UserId), Context.ConnectionAborted);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        try
        {
            if (Context.Items.TryGetValue(WorkerKey, out var item) && item is WorkerConnection worker &&
                LiveWorkers.Remove(worker))
            {
                await registry.DisconnectAsync(worker, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            // The durable expiry sweep also recovers jobs if this process or the database is unavailable.
            logger.LogWarning(new EventId(7110, "WorkerDisconnectFailed"),
                "Worker disconnect ended with {ExceptionType}, awaiting lease expiry", ex.GetType().Name);
        }
        finally { await base.OnDisconnectedAsync(exception); }
    }

    // An older server must reject this method instead of treating a private PC as a provider.
    public Task JoinPersonalTasks(HardwareCapabilitiesDto? capabilities)
    {
        // Pausing public sharing can reuse the existing connection and its personal lease.
        var current = capabilities ?? Worker.Capabilities ?? throw new HubException("A hardware profile is required.");
        return RegisterAsync(string.Empty, current with { PersonalOnly = true });
    }

    public Task JoinProfiledTasks(HardwareCapabilitiesDto capabilities)
    {
        if (capabilities is not { ProtocolVersion: HardwareCapabilitiesDto.ProfileProtocol, Engines: not null })
            throw new HubException("A versioned worker profile is required.");
        return RegisterAsync(string.Empty, capabilities);
    }

    public Task JoinAvailableTasks(string userId, string role, HardwareCapabilitiesDto? hardwareCapabilities = null)
    {
        if (hardwareCapabilities is { ProtocolVersion: >= HardwareCapabilitiesDto.ProfileProtocol })
            throw new HubException("Use the versioned worker registration.");
        return RegisterAsync(userId, hardwareCapabilities);
    }

    private async Task RegisterAsync(string userId, HardwareCapabilitiesDto? hardwareCapabilities)
    {
        var provider = UserId;
        if (!string.IsNullOrEmpty(userId) && userId != provider)
            throw new HubException("User mismatch.");

        if (hardwareCapabilities is not null)
        {
            var identifier = Context.GetHttpContext()?.Request.Query["deviceIdentifier"].ToString();
            if (string.IsNullOrWhiteSpace(identifier)) throw new HubException("A device identifier is required.");
            var worker = await registry.JoinAsync(provider, identifier, Context.ConnectionId,
                hardwareCapabilities, Context.ConnectionAborted);
            if (worker is null) throw new HubException("Update this worker and check its available resources.");
            Context.Items[WorkerKey] = worker;
            LiveWorkers.Register(worker);
            assignmentService.SignalWork();
        }

        // A browser can subscribe to redacted availability events. It does not become an execution target.
        if (hardwareCapabilities?.PersonalOnly == true)
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, ProvidersGroupName, Context.ConnectionAborted);
        else
            await Groups.AddToGroupAsync(Context.ConnectionId, ProvidersGroupName, Context.ConnectionAborted);
        await Groups.AddToGroupAsync(Context.ConnectionId, ProviderGroupName(provider), Context.ConnectionAborted);
    }

    public async Task JoinTask(Guid taskId)
    {
        if (!await DispatchQueries.CanObserve(db, taskId, UserId, Context.ConnectionAborted))
            throw new HubException("Task unavailable.");
        await Groups.AddToGroupAsync(Context.ConnectionId, TaskGroupName(taskId), Context.ConnectionAborted);
    }

    public Task LeaveTask(Guid taskId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, TaskGroupName(taskId), Context.ConnectionAborted);

    public Task BroadcastAvailableTasks()
    {
        _ = Worker;
        assignmentService.SignalWork();
        return Task.CompletedTask;
    }

    public async Task AcceptSubtask(Guid subtaskId)
    {
        var worker = Worker;
        var assignment = await assignmentService.AcceptSubtaskAsync(
            subtaskId, worker.ProviderId, worker.Id, Context.ConnectionAborted);
        if (assignment is null) throw new HubException("Work is not available for this device.");
        await DispatchEvents.AssignedAsync(Clients, assignment);
    }

    // Clients without a lease cannot safely acknowledge or mutate a later attempt on the same machine.
    public Task ReportProgress(Guid subtaskId, int progress) =>
        throw new HubException("Use ReportLeaseProgress with the assigned lease.");

    public Task AcknowledgeExecutionStart(Guid subtaskId) =>
        throw new HubException("Use ReportLeaseProgress with the assigned lease.");

    public async Task ReportLeaseProgress(Guid subtaskId, Guid leaseId, int progress)
    {
        var lease = RequireLease(subtaskId, leaseId);
        var update = await assignmentService.UpdateProgressAsync(lease, progress, Context.ConnectionAborted);
        if (update is null) throw new HubException("The worker lease is no longer active.");
        if (update.Changed) await DispatchEvents.ProgressAsync(Clients, update.Subtask, lease.ProviderId);
    }

    public async Task<GuidanceReservationDto> ReserveGuidance(Guid subtaskId, Guid leaseId, bool direct)
    {
        var leader = RequireLease(subtaskId, leaseId);
        if (!direct || await assignmentService.ReserveGuidanceAsync(leader, Context.ConnectionAborted) is not { } pair)
            return new(null, null, "guidance_unavailable");
        var link = activations.Pair(leader, pair);
        await NotifyActivationAsync(DispatchEvents.AssignedAsync(Clients, pair.Grant with { GuidanceLink = link.Receiver }));
        return new(GuidanceSeat.Session(pair.Receipt), link.Sender);
    }

    public Task<bool> ConfirmGuidance(GuidanceReceiptDto receipt) =>
        assignmentService.ConfirmGuidanceAsync(RequireLease(receipt.SubtaskId, receipt.LeaseId),
            receipt, Context.ConnectionAborted);

    public async Task<ActivationLinkDto[]> OfferActivations(SubmitResultDto result)
    {
        var source = RequireLease(result.SubtaskId, result.LeaseId);
        var ct = Context.ConnectionAborted;
        var proposal = await assignmentService.PrepareActivationsAsync(source, result, ct);
        if (proposal == null) return [];
        if (await activations.JoinAsync(proposal, async parts =>
        {
            var routes = await assignmentService.ReserveActivationJoinAsync(parts, ct);
            if (routes == null) return null;
            var links = routes.Select((route, i) => activations.Pair(parts[i].Work.Lease, route)).ToArray();
            await NotifyActivationAsync(DispatchEvents.AssignedAsync(Clients, routes[0].Grant with
            {
                ActivationLinks = links.Select(pair => pair.Receiver).ToArray()
            }));
            return links.Select(pair => pair.Sender).ToArray();
        }, ct) is { } joined) return joined;

        var grants = await assignmentService.ReserveActivationsAsync(proposal, ct);
        var pairs = grants.Select(g => (g.Grant, Link: activations.Pair(source, g))).ToArray();
        await NotifyActivationAsync(Task.WhenAll(pairs.Select(p => DispatchEvents.AssignedAsync(Clients,
            p.Grant with { ActivationLinks = [p.Link.Receiver] }))));
        return pairs.Select(p => p.Link.Sender).ToArray();
    }

    public async Task<int[]> ClaimActivationUploads(Guid subtaskId, Guid leaseId) =>
        await assignmentService.ClaimActivationUploadsAsync(RequireLease(subtaskId, leaseId), Context.ConnectionAborted)
            ?? throw new HubException("The activation offer is no longer active.");

    public async Task<bool> ActivationReady(Guid subtaskId, Guid leaseId) =>
        await assignmentService.ActivationReadyAsync(RequireLease(subtaskId, leaseId), Context.ConnectionAborted)
            ?? throw new HubException("The worker lease is no longer active.");

    public async Task<bool> ConfirmActivation(ActivationReceiptDto receipt)
    {
        var receiver = RequireLease(receipt.SubtaskId, receipt.LeaseId);
        var accepted = await assignmentService.ConfirmActivationAsync(receiver, receipt, Context.ConnectionAborted);
        if (accepted?.Completed is { } result)
            await NotifyActivationAsync(DispatchEvents.CompletedAsync(Clients, result, result.Subtask.AssignedProviderId!, null));
        return accepted != null;
    }

    // The SQL reservation or receipt has already committed. A disconnected subscriber
    // must not cause either endpoint to discard the only copy of a verified input.
    private async Task NotifyActivationAsync(Task notification)
    {
        try { await notification; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning(new EventId(7111, "ActivationNotificationFailed"),
                "Activation notification ended with {ExceptionType} after commit", ex.GetType().Name);
        }
    }

    public async Task SubmitResult(SubmitResultDto result)
    {
        var lease = RequireLease(result.SubtaskId, result.LeaseId);
        Completion? completion;
        try { completion = await assignmentService.CompleteSubtaskAsync(lease, result, Context.ConnectionAborted); }
        catch (ArtifactStorageUnavailableException ex) { throw new HubException(ex.Message); }
        if (completion is null) throw new HubException("The result or the worker lease was rejected.");
        if (!completion.Replay)
            await DispatchEvents.CompletedAsync(Clients, completion, lease.ProviderId, result.Outputs);
    }

    public async Task FailedResult(FailedResultDto result)
    {
        var lease = RequireLease(result.SubtaskId, result.LeaseId);
        var failure = await assignmentService.FailSubtaskAsync(lease, Context.ConnectionAborted);
        if (failure is null) throw new HubException("The worker lease is no longer active.");
        await DispatchEvents.FailedAsync(Clients, failure, lease.ProviderId);
    }

    public async Task ReportCapacity(AvailableCapacityDto metrics)
    {
        var worker = Worker;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (Context.Items.TryGetValue(LastCapacityReport, out var stamp) && stamp is long previous &&
            System.Diagnostics.Stopwatch.GetElapsedTime(previous, now).TotalSeconds < 15) return;
        Context.Items[LastCapacityReport] = now;
        if (metrics is null || !await registry.UpdateCapacityAsync(worker, metrics, Context.ConnectionAborted))
            throw new HubException("Invalid or obsolete capacity report.");
    }

    public async Task ReportCachedModels(IReadOnlyList<string> modelUrls)
    {
        if (modelUrls is null || !await registry.ReplaceCachedModelsAsync(Worker, modelUrls, Context.ConnectionAborted))
            throw new HubException("The worker is not available.");
    }

    public static Task DispatchPendingSubtaskAsync(
        IHubContext<TaskHub, ITaskHubClient> hubContext, TaskAssignmentService assignmentService,
        CancellationToken cancellationToken = default)
    {
        // Enqueue after persistence even if the submitting HTTP client has gone away.
        ArgumentNullException.ThrowIfNull(hubContext);
        assignmentService.SignalWork();
        return Task.CompletedTask;
    }

    public static int GetConnectedNodesCount() => LiveWorkers.PublicCount;
    public static int GetConnectedProvidersCount() => LiveWorkers.PublicProviders;
    public static (int TotalDevices, int TotalProviders, int TotalConnections) GetConnectionStats() =>
        (LiveWorkers.PublicCount, LiveWorkers.PublicProviders, LiveWorkers.PublicCount);

    public static SubtaskDto CreateAvailabilityDto(Subtask subtask) => ProviderListings.Summary(subtask);

    public static TaskDto BuildTaskDto(Data.Entities.Task task, int? subtaskCount = null) => new()
    {
        Id = task.Id, Name = task.Name, Type = task.Type, Status = task.Status, Personal = task.Personal, Mixed = task.Mixed,
        EstimatedCost = task.EstimatedCost, FillBindingsViaApi = task.FillBindingsViaApi,
        CreatedAt = task.CreatedAt, SubtasksCount = subtaskCount ?? task.Subtasks.Count
    };
}
