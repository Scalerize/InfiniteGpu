using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Language.Domain;

internal sealed record LanguageSpec(string RunMode, LanguageStageDto Language, ClusterJob Job,
    SubtaskDto.ExecutionSpecDto.ShardDescriptorDto Shard, SubtaskDto.PartitionDto Partition, Guid? ResumeFromTaskId,
    DeferredPlacement? Deferred = null)
{
    // Server-only proof on every rank. Older jobs may carry only the pinned
    // files and are checked from those sources before placement.
    internal const string ReaderKey = "\"zip64Reader\":";
    internal const string Zip64Marker = ReaderKey + "true";
    internal const string ArchiveSuffix = ".bin\"";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Zip64Reader => Job?.Model?.Sources?.Any(f => f.Name.EndsWith(".bin", StringComparison.Ordinal)) == true
        ? Job.Model.RequiresZip64Reader : null;

    public long? MediaEffort { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? TensorEffort { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? CodebookFiles { get; init; }
}
internal sealed record LanguageParameters(string? Prompt, string? DatasetUrl = null, string? DatasetSha256 = null,
    IReadOnlyList<string>? Stop = null)
{
    public ProjectedInputs? Media { get; init; }
}

/// <summary>Private data consumed only by the first language lease. File URLs are signed at connection time.</summary>
internal sealed record ProjectedInputs(MediaLayout Layout, ProjectedInput[] Items);
internal sealed record ProjectedInput(string? Prompt, ProjectedFile[] Files);
internal sealed record ProjectedFile(Guid Producer, Guid Lease, long Bytes, string Sha256);

/// <summary>The request as accepted, before optional concurrency, tiling and precision adjustments.
/// Only the leader needs these private hints. Old queued requests default to automatic placement.</summary>
internal sealed record DeferredPlacement(int InputTokens, bool AllowNativeBfloat16,
    int RequestedWorkers = 0, bool Queued = true, Workload? Original = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DecoderPreference? Preference { get; init; }
}
internal sealed record MemberRow(Guid JobId, string Owner, int Index, int Count, string Spec, string Parameters,
    Guid Subtask, Guid LeaseId, Guid Device, string Provider, string Connection, long Ram, DateTime Acquired);
internal sealed record ReservedMember(string Owner, WorkerLease Lease, WorkerAssignment Assignment, long Ram,
    DateTime Acquired, Guid? ResumeFromTaskId, LanguageParameters? Source = null, bool ApiCompletion = false);
internal sealed record PreparedJob(LanguagePlanDto Plan, ClusterJob Job, Guid?[] Preferred, DeferredPlacement? Deferred = null);
internal sealed record SavedTask(string User, Guid Id, string? Name, TaskType Type, string? Model,
    InfiniteGPU.Contracts.Models.TaskStatus Status, DateTime CreatedAt, int Count, string Spec, string Parameters,
    string? SubmissionSha256, bool Personal, bool Mixed, decimal EstimatedCost);
internal sealed record AdapterRow(int Index, int Count, Guid SubtaskId, string Spec, string? Results, Guid? LeaseId);
