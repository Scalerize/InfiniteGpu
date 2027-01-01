using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using InfiniteGPU.Contracts.Models;
using TaskStatusEnum = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Data.Entities;

public class Task
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(256)]
    public string? Name { get; set; }

    [MaxLength(64)]
    public string? SubmissionSha256 { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    /// <summary>
    /// Stored as integer representation of <see cref="TaskType" />.
    /// </summary>
    public TaskType Type { get; set; }

    /// <summary>
    /// Persistent storage URI for the uploaded ONNX model (blob or local path).
    /// </summary>
    [MaxLength(2048)]
    public string? OnnxModelBlobUri { get; set; }

    /// <summary>
    /// Persistent storage URI for the uploaded Optimizer ONNX model.
    /// </summary>
    [MaxLength(2048)]
    public string? OptimizerModelBlobUri { get; set; }

    /// <summary>
    /// Persistent storage URI for the uploaded Checkpoint file.
    /// </summary>
    [MaxLength(2048)]
    public string? CheckpointBlobUri { get; set; }

    /// <summary>
    /// Persistent storage URI for the uploaded Evaluation ONNX model.
    /// </summary>
    [MaxLength(2048)]
    public string? EvalModelBlobUri { get; set; }
    
    /// <summary>
    /// Stored as integer representation of <see cref="TaskStatus" />.
    /// </summary>
    public TaskStatusEnum Status { get; set; } = TaskStatusEnum.Pending;

    public bool FillBindingsViaApi { get; set; }

    // Chosen at admission and inherited by every stage, including retries.
    public bool Personal { get; set; }
    public bool Mixed { get; set; }

    public long RequiredRamBytes { get; set; }

    public long RequiredVideoMemoryBytes { get; set; }

    public long RequiredDiskBytes { get; set; }

    public double RequiredComputeTops { get; set; }

    public double RequiredNetworkMbps { get; set; }

    public bool RequiresGpu { get; set; }

    public bool RequiresNpu { get; set; }

    [Column(TypeName = "decimal(4,3)")]
    public decimal ResourceSafetyFactor { get; set; } = 0.80m;

    // Null on grandfathered work. Each new job keeps the exact rate card used at admission.
    public string? PricingJson { get; set; }
    // Omitted from assignment DTOs. Only public tool declarations and approved context are stored.
    public string? ToolPolicyJson { get; set; }
    public string? ToolContextJson { get; set; }
    public Guid? ToolRootId { get; set; }
    public Guid? PreviousToolTaskId { get; set; }
    public Guid? BillingKeyId { get; set; }
    public Guid? TemplateId { get; set; }
    public int? TemplateVersion { get; set; }
    [MaxLength(64)] public string? ReplayKey { get; set; }
    public DateTime? RegionExpiresAtUtc { get; set; }
    public long? RegionMaxOutputBytes { get; set; }
    [MaxLength(64)] public string? RequestHash { get; set; }
    [Column(TypeName = "decimal(28,12)")]
    public decimal ReferenceHourly { get; set; }
    public bool Synthetic { get; set; }
    public ICollection<TaskItem> Items { get; set; } = [];
    [Column(TypeName = "decimal(28,12)")]
    public decimal? ChargedUsd { get; set; }

    [Column(TypeName = "decimal(28,12)")]
    public decimal EstimatedCost { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? UpdatedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    public DateTime? LastProgressAtUtc { get; set; }

    public DateTime? LastHeartbeatAtUtc { get; set; }

    [Column(TypeName = "decimal(5,2)")]
    public decimal CompletionPercent { get; set; }

    [Timestamp]
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    [ForeignKey("UserId")]
    public virtual ApplicationUser User { get; set; } = null!;

    public virtual ICollection<Subtask> Subtasks { get; set; } = new List<Subtask>();

    public virtual ICollection<Withdrawal> Withdrawals { get; set; } = new List<Withdrawal>();

    public virtual ICollection<TaskInferenceBinding> InferenceBindings { get; set; } = new List<TaskInferenceBinding>();

    public virtual ICollection<TaskOutputBinding> OutputBindings { get; set; } = new List<TaskOutputBinding>();

    public virtual ICollection<ExecutionPlan> ExecutionPlans { get; set; } = new List<ExecutionPlan>();
}

[Owned]
public class TaskInferenceBinding
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(256)]
    public string TensorName { get; set; } = string.Empty;
 
    public InferencePayloadType PayloadType { get; set; } = InferencePayloadType.Json;

    public string? Payload { get; set; }

    [MaxLength(2048)]
    public string? FileUrl { get; set; }
}

[Owned]
public class TaskOutputBinding
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(256)]
    public string TensorName { get; set; } = string.Empty;

    public InferencePayloadType PayloadType { get; set; } = InferencePayloadType.Json;

    [MaxLength(2048)]
    public string? FileUrl { get; set; }

    [MaxLength(50)]
    public string? FileFormat { get; set; }
}

