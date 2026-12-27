using System.Collections.Generic;
using InfiniteGPU.Contracts.Models;
using TypedSignalR.Client;

namespace InfiniteGPU.Contracts;

[Hub]
public interface ITaskHub
{
    Task JoinAvailableTasks(string userId, string role, HardwareCapabilitiesDto? hardwareCapabilities = null);
    Task JoinPersonalTasks(HardwareCapabilitiesDto? capabilities);
    // A previous server must reject a partial engine profile instead of assigning legacy ONNX jobs.
    Task JoinProfiledTasks(HardwareCapabilitiesDto capabilities);
    Task JoinTask(Guid taskId);
    Task LeaveTask(Guid taskId);
    Task BroadcastAvailableTasks();
    Task AcceptSubtask(Guid subtaskId);
    Task ReportProgress(Guid subtaskId, int progress);
    Task ReportLeaseProgress(Guid subtaskId, Guid leaseId, int progress);
    Task AcknowledgeExecutionStart(Guid subtaskId);
    Task<GuidanceReservationDto> ReserveGuidance(Guid subtaskId, Guid leaseId, bool direct);
    Task<bool> ConfirmGuidance(GuidanceReceiptDto receipt);
    Task<ActivationLinkDto[]> OfferActivations(SubmitResultDto result);
    Task<bool> ConfirmActivation(ActivationReceiptDto receipt);
    Task<int[]> ClaimActivationUploads(Guid subtaskId, Guid leaseId);
    Task<bool> ActivationReady(Guid subtaskId, Guid leaseId);
    Task SubmitResult(SubmitResultDto result);
    Task FailedResult(FailedResultDto result);
    Task ReportCachedModels(IReadOnlyList<string> modelUrls);
    Task ReportCapacity(AvailableCapacityDto metrics);
}
