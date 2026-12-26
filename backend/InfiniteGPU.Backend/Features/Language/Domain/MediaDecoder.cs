using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>Only the geometry is known at admission. Individual file lengths, hashes and leases
/// are fixed after the last encoder window is complete, under the parent task lock.</summary>
internal sealed record MediaBudget(HubRevision Model, MediaLayout? Layout, int PromptTokens, long FileBytes,
    int Sequences, int OutputTokens, int Context, string Precision, long TargetMemory, int RequestedWorkers)
{
    internal int SourceWindows { get; init; }
    internal int[]? ExpectedWindows { get; init; }
    internal int DecoderSequences => SourceWindows == 0 ? Sequences : SourceWindows;
}

internal sealed record MediaDecoder(ClusterJob Job, MediaLayout? Layout, Guid?[] Preferred)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long[]? DiskReservations { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? ExpectedWindows { get; init; }

    internal bool PredictsCodes => Job.Model.Config.Hybrid?.Feedback != null;
    [JsonIgnore] internal string? PromptField => Job.Model.Config.CrossAttention is { } source
        ? source.VariableRows ? null : "language"
        : "prompt";
    [JsonIgnore] internal long PeakBytes => Job.Layers.Max(range =>
        PipelinePlanner.EstimateBytes(Job.Model.Config.Shape, Job.Workload, range));
    [JsonIgnore] internal long DiskBytes => DiskReservations?.Max() ?? Job.Layers.Max(range =>
        PipelinePlanner.DiskBytes(Job.Model.Config.Shape, Job.Workload, range));

    internal static MediaDecoder? Place(Guid task, MediaBudget budget, LanguageOptions policy,
        WorkerOffer[] offers, PlacementOptions routing, Func<string, string, bool>? direct, CancellationToken ct)
    {
        var config = budget.Model.Config;
        bool codes = config.Hybrid?.Feedback != null;
        if (codes != (budget.Layout == null) || (codes ? budget.FileBytes != 0 : budget.FileBytes <= 0))
            throw new InvalidDataException("Incompatible decoder input or output.");
        budget.Layout?.Validate(config.Shape);
        int limit = Math.Min(policy.MaxContext, config.MaxPositionEmbeddings);
        long steps = config.CrossAttention?.VariableRows == true
            ? ((long)budget.OutputTokens - 1) * budget.Sequences + budget.DecoderSequences
            : (long)budget.OutputTokens * budget.DecoderSequences;
        if (budget.OutputTokens < 1 || budget.Sequences < 1 || budget.DecoderSequences < budget.Sequences ||
            budget.DecoderSequences > policy.MaxInferenceSequences ||
            steps > policy.MaxNewTokens || budget.PromptTokens > limit ||
            budget.Context > limit || budget.Context > 0 && budget.Context < budget.PromptTokens ||
            offers.Length == 0) return null;
        int context = budget.Context > 0 ? budget.Context :
            (int)Math.Min(limit, (long)budget.PromptTokens + budget.OutputTokens);
        bool native = DecoderWorkload.NativeBfloat16(config);
        if (!native && budget.Precision == "bfloat16") return null;
        int precision = DecoderWorkload.Precision(config, budget.Precision, policy);
        var work = DecoderWorkload.Create(budget.Model, policy, context, 1, precision, budget.OutputTokens,
            mediaBytes: budget.FileBytes);
        var shape = config.Shape;
        // An explicit stage preference is honoured when the fleet can meet it. A smaller
        // live cohort or a larger required cut must not prevent a feasible request.
        int ranks = budget.RequestedWorkers > shape.Layers && budget.Model.HasTensorRanges
            ? Math.Max(shape.Layers, TensorSlice.MaximumRanks(shape)) : shape.Layers;
        int requested = Math.Min(budget.RequestedWorkers, Math.Min(routing.MaximumStages, Math.Min(offers.Length, ranks)));
        bool allowBfloat16 = native && budget.Precision == "auto";
        var devices = budget.TargetMemory <= 0 ? offers : offers.Select(o => o with
        {
            MemoryBytes = Math.Min(o.MemoryBytes, budget.TargetMemory)
        }).ToArray();
        var attempt = DecoderPlacement.Fit(budget.Model, work, devices, requested, routing, allowBfloat16, policy, direct, ct);
        if (attempt.Placement == null && requested > 0)
            attempt = DecoderPlacement.Fit(budget.Model, work, devices, 0, routing, allowBfloat16, policy, direct, ct);
        if (attempt.Placement is not { Stages: var stages }) return null;
        var job = new ClusterJob(task, budget.Model, attempt.Workload, stages.Select(s => s.Layers).ToArray(),
            budget.OutputTokens, 0, 0, policy.MaxTrainingSteps, policy.FrameBytes,
            JsonLines: budget.Sequences > 1, SequenceCount: budget.Sequences) { SourceWindows = budget.SourceWindows };
        job.ValidatePurpose(estimate: true);
        return new(job, budget.Layout, WorkerProfile.Preferred(stages))
        {
            ExpectedWindows = budget.ExpectedWindows,
            DiskReservations = WorkerProfile.StorageReservations(shape, job.Workload, stages, devices)
        };
    }
}
