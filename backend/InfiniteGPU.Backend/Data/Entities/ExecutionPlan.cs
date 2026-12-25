using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Data.Entities;

public sealed class ExecutionPlan
{
    [Key] public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public Guid? CompilerLeaseId { get; set; }
    [MaxLength(64)] public string? SubmissionSha256 { get; set; }
    public ExecutionPlanStatus Status { get; set; } = ExecutionPlanStatus.Compiling;
    [MaxLength(64)] public string SourceModelSha256 { get; set; } = string.Empty;
    public int MicroBatchCount { get; set; } = 1;
    // A cooperative decoder follows the media stages. Never distribute its prompts to encoder workers.
    public string? MediaDecoderJson { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
    [ForeignKey(nameof(TaskId))] public Task Task { get; set; } = null!;
    public ICollection<ExecutionStage> Stages { get; set; } = new List<ExecutionStage>();
}

public sealed class ExecutionStage
{
    [Key] public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ExecutionPlanId { get; set; }
    public int Index { get; set; }
    public int TopologyLevel { get; set; }
    [MaxLength(2048)] public string ModelBlobUri { get; set; } = string.Empty;
    [MaxLength(64)] public string ModelSha256 { get; set; } = string.Empty;
    public long ModelSizeBytes { get; set; }
    public long EstimatedPeakMemoryBytes { get; set; }
    [Column(TypeName = "nvarchar(max)")] public string InputNamesJson { get; set; } = "[]";
    [Column(TypeName = "nvarchar(max)")] public string OutputNamesJson { get; set; } = "[]";
    [Column(TypeName = "nvarchar(max)")] public string PredecessorIndicesJson { get; set; } = "[]";
    public bool IsTerminal { get; set; }
    [ForeignKey(nameof(ExecutionPlanId))] public ExecutionPlan ExecutionPlan { get; set; } = null!;
    public ICollection<Subtask> Attempts { get; set; } = new List<Subtask>();
}

/// <summary>Persistent reservation used to avoid over-committing a device and to recover expired work.</summary>
public sealed class ExecutionLease
{
    [Key] public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SubtaskId { get; set; }
    public Guid DeviceId { get; set; }
    [MaxLength(450)] public string ProviderUserId { get; set; } = string.Empty;
    public DateTime AcquiredAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? ReleasedAtUtc { get; set; }
    [ForeignKey(nameof(SubtaskId))] public Subtask Subtask { get; set; } = null!;
    [ForeignKey(nameof(DeviceId))] public Device Device { get; set; } = null!;
}
