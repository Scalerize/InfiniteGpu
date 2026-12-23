using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace InfiniteGPU.Backend.Data.Entities;

public class Device
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    [MaxLength(128)]
    public string DeviceIdentifier { get; set; } = string.Empty;

    [Required]
    [Column("ProviderUserId")]
    public string ProviderUserId { get; set; } = string.Empty;

    [MaxLength(256)]
    public string? DisplayName { get; set; }

    public bool IsConnected { get; set; }

    public int ProtocolVersion { get; set; }

    public bool SupportsPipelines { get; set; }
    [MaxLength(48)] public string? PipelineRuntime { get; set; }
    [Column(TypeName = "decimal(18,6)")] public decimal MinimumGrossHourly { get; set; }
    // Connection state. A signed-in PC is personal-only while public sharing is off.
    public bool PersonalOnly { get; set; }

    public bool SupportsLanguage { get; set; }
    public long LanguageMemoryBytes { get; set; }
    public long LanguageCacheBytes { get; set; }
    public double? MemoryBandwidthGBps { get; set; }

    [MaxLength(128)]
    public string? LastConnectionId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime? LastConnectedAtUtc { get; set; }

    public DateTime? LastDisconnectedAtUtc { get; set; }

    public DateTime? LastSeenAtUtc { get; set; }

    public DateTime? CapabilitiesMeasuredAtUtc { get; set; }

    public long TotalRamBytes { get; set; }

    public long AvailableRamBytes { get; set; }

    public long TotalVideoMemoryBytes { get; set; }

    public long AvailableVideoMemoryBytes { get; set; }

    public long AvailableDiskBytes { get; set; }

    public double? ComputeTops { get; set; }

    public double? NetworkMbps { get; set; }

    public double? NetworkLatencyMs { get; set; }

    public bool HasGpu { get; set; }

    public bool HasNpu { get; set; }

    [MaxLength(128)]
    public string? ExecutionProvider { get; set; }

    public int MaxConcurrentTasks { get; set; } = 1;

    [Column(TypeName = "nvarchar(max)")]
    public string? HardwareCapabilitiesJson { get; set; }

    [ForeignKey(nameof(ProviderUserId))]
    public virtual ApplicationUser Provider { get; set; } = null!;

    public virtual ICollection<Subtask> Subtasks { get; set; } = new List<Subtask>();

    public virtual ICollection<DeviceModelCache> CachedModels { get; set; } = new List<DeviceModelCache>();
}
