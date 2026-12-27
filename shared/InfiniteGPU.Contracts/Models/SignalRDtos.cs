namespace InfiniteGPU.Contracts.Models;

public sealed class SubtaskProgressUpdateDto
{
    public SubtaskDto Subtask { get; init; } = new();
    public string ProviderUserId { get; init; } = string.Empty;
    public int Progress { get; init; }
    public LanguageProgressDto? Language { get; init; }
    public DateTime LastHeartbeatAtUtc { get; init; } // DateTime in backend, DateTime or DateTimeOffset?
    // Backend uses DateTime.UtcNow. Contracts usually prefer DateTimeOffset for clarity, but if backend sends DateTime, deserializer handles it.
    // Let's stick to DateTime to match Backend, or verify.
    // Backend uses DateTime.UtcNow. DTO has DateTime? LastHeartbeatAtUtc.
}

/// <summary>Usable resources on a single worker, after reservations and safety margins. No device ID is shared.</summary>
public sealed record StageCapacityDto(long MemoryBytes, long DiskBytes)
{
    /// <summary>Paired capacity of the same PC after accounting for the SGD
    /// checkpoint and gradient barrier. Null for ordinary inference offers.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? OptimizerMemoryBytes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? OptimizerDiskBytes { get; init; }

    public static long RequiredDisk(long modelBytes) => Math.Max(checked(modelBytes * 2), 64L << 20);
}

/// <summary>One end of a single, private WebRTC rendezvous. Never persisted in pipeline parameters.</summary>
public sealed record ActivationLinkDto(Guid SourceId, Guid ReceiverId, int OutputIndex, int InputIndex,
    string Ticket, int NegotiationSeconds, Guid? Receipt = null);

public sealed record ActivationReceiptDto(Guid SubtaskId, Guid LeaseId, Guid SourceId, int OutputIndex,
    long Bytes, string Sha256, Guid Receipt);

public sealed record GuidanceReservationDto(Guid? Scope, ActivationLinkDto? Link, string? Diagnostic = null);
public sealed record GuidanceReceiptDto(Guid SubtaskId, Guid LeaseId, Guid SourceId, Guid Receipt, ExecutionMetricsDto Metrics);

public sealed class ExecutionRequestedDto
{
    public ActivationLinkDto[]? ActivationLinks { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ActivationLinkDto? GuidanceLink { get; init; }
    /// <summary>Only sent to the worker compiling an ONNX graph.</summary>
    public StageCapacityDto[]? CompilerCapacities { get; init; }
    /// <summary>A stricter server tensor ceiling, independently of in-memory or disk-backed compilation.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? CompilerTensorBytes { get; init; }
    /// <summary>Tensor budget of a compiled stage, excluding the native process overhead.</summary>
    public long? GraphBytes { get; init; }
    public bool Personal { get; init; }

    /// <summary>Identifies one device reservation. Only the assigned worker receives it.</summary>
    public Guid LeaseId { get; init; }
    public SubtaskDto Subtask { get; init; } = new();
    public string ProviderUserId { get; init; } = string.Empty;
    public DateTime RequestedAtUtc { get; init; }
}

public sealed class ExecutionAcknowledgedDto
{
    public SubtaskDto Subtask { get; init; } = new();
    public string ProviderUserId { get; init; } = string.Empty;
    public DateTime AcknowledgedAtUtc { get; init; }
}

public sealed class SubtaskCompletionDto
{
    public SubtaskDto Subtask { get; init; } = new();
    public string ProviderUserId { get; init; } = string.Empty;
    public DateTime? CompletedAtUtc { get; init; }
    public object? Results { get; init; }
}

public sealed class SubtaskFailureDto
{
    public SubtaskDto Subtask { get; init; } = new();
    public string ProviderUserId { get; init; } = string.Empty;
    public DateTime? FailedAtUtc { get; init; }
    public bool WasReassigned { get; init; }
    public bool TaskFailed { get; init; }
    public object? Error { get; init; }
}

public sealed class AvailableSubtasksChangedDto
{
    public Guid SubtaskId { get; init; }
    public Guid TaskId { get; init; }
    public SubtaskStatus Status { get; init; }
    public string? AcceptedByProviderId { get; init; }
    public string? CompletedByProviderId { get; init; }
    public string? FailedByProviderId { get; init; }
    public bool WasReassigned { get; init; } // Default false
    public DateTime TimestampUtc { get; init; }
    public SubtaskDto Subtask { get; init; } = new();
    public string? CreatedByUserId { get; set; }
}
