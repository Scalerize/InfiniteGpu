namespace InfiniteGPU.Backend.Features.Subtasks.Queries;

public sealed record ProviderDevice(Guid Id, string? DisplayName, bool IsCurrent, bool Connected,
    bool Busy, DateTime? LastSeenAtUtc, int CompletedLast24Hours, DeviceMeasurementsDto? Measurements, bool PersonalOnly,
    ClientDeviceKind DeviceKind, DeviceOperatingSystem OperatingSystem);

public sealed record ProviderDevicesPage(IReadOnlyList<ProviderDevice> Items, Guid? Next);

public sealed record ProviderHistoryItem(Guid Id, Guid TaskId, TaskType TaskType, Guid DeviceId, bool Personal,
    SubtaskStatus Status, int Progress, DateTime CreatedAtUtc, DateTime? StartedAtUtc, DateTime? CompletedAtUtc,
    DateTime? FailedAtUtc, double? DurationSeconds, decimal? CostUsd, TaskResourceRequirementsDto ResourceRequirements);
