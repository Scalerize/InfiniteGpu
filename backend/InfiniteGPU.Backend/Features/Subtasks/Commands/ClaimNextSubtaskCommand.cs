namespace InfiniteGPU.Backend.Features.Subtasks.Commands;

public sealed record ClaimNextSubtaskCommand(string ProviderUserId, Guid DeviceId);

