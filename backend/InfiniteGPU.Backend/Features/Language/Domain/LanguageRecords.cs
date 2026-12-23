using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Language.Domain;

internal sealed record LanguageSpec(string RunMode, LanguageStageDto Language, ClusterJob Job,
    object Shard, SubtaskDto.PartitionDto Partition, Guid? ResumeFromTaskId);
internal sealed record LanguageParameters(string? Prompt, string? DatasetUrl = null, string? DatasetSha256 = null,
    IReadOnlyList<string>? Stop = null);
internal sealed record WorkerProfile(Guid Id, long Ram, long Disk, long MemoryLimit, long CacheLimit,
    double? MemoryBandwidth, double? Link, double? Latency, string? Cached);
internal sealed record MemberRow(Guid JobId, string Owner, int Index, int Count, string Spec, string Parameters,
    Guid Subtask, Guid LeaseId, Guid Device, string Provider, string Connection, long Ram, DateTime Acquired);
internal sealed record ReservedMember(string Owner, WorkerLease Lease, WorkerAssignment Assignment, long Ram,
    DateTime Acquired, Guid? ResumeFromTaskId, LanguageParameters? Source = null, bool ApiCompletion = false);
internal sealed record PreparedJob(LanguagePlanDto Plan, ClusterJob Job, Guid?[] Preferred);
internal sealed record SavedTask(string User, Guid Id, string? Name, TaskType Type, string? Model,
    InfiniteGPU.Contracts.Models.TaskStatus Status, DateTime CreatedAt, int Count, string Spec, string Parameters,
    string? SubmissionSha256, bool Personal);
internal sealed record AdapterRow(int Index, int Count, Guid SubtaskId, string Spec, string? Results, Guid? LeaseId);
