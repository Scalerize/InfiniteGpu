using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;

namespace InfiniteGPU.Backend.Features.Templates.Application;

// Only sizes are needed to reconsider a provisional cut. Do not fetch a batch of
// prompts, signed input URLs or uploaded files while the task is waiting.
internal sealed record PipelineSizes(long MaxBinaryBytes, int TextBytes, int Labels, bool Audio, bool Video)
{
    internal static PipelineSizes Measure(BoundInputs inputs)
    {
        int text = 0, labels = 0;
        bool audio = false, video = false;
        foreach (var row in inputs.Items)
        {
            foreach (var value in row.Values)
                if (value.ValueKind == JsonValueKind.String)
                    text = Math.Max(text, Encoding.UTF8.GetByteCount(value.GetString()!));
            if (row.TryGetValue("labels", out var list) && list.ValueKind == JsonValueKind.Array)
                labels = Math.Max(labels, list.GetArrayLength());
            audio |= row.ContainsKey("audio");
            video |= row.ContainsKey("video");
        }
        return new(inputs.MaxBinaryBytes, text, labels, audio, video);
    }
}

internal sealed record DeferredPipeline(PipelineSizes Sizes, int Requested, long Target, int Windows,
    TextInputBudget? Text, PipelineLimits Policy)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeferredMedia? Media { get; init; }

    // The existing passage rows retain their text, order and assembly boundaries.
    // Only the count of distinct outputs is needed to recheck the run budget.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AssemblyItems { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public GuidancePreference Guidance { get; init; }
}

// Keep only the options and measured audio headers that cannot be recovered
// from a pinned pipeline. Never copy text, file links or preset values into a descriptor.
internal sealed record DeferredMedia(int ContextTokens, int WorkerCount, string Precision,
    PartitioningOptionsDto? Partitioning, WaveHeader[] Waves);

internal sealed record WaitingPipelineSpec(
    [property: JsonPropertyOrder(-2)] DeferredPipeline DeferredPipeline,
    PipelineJob Pipeline, Guid?[]? Preferences) : PipelineSpec("pipeline", Pipeline, Preferences)
{
    internal const string Prefix = "{\"deferredPipeline\":{";
}

internal sealed partial record PipelineSchedule
{
    internal DeferredPipeline? Deferred { get; init; }

    internal static PipelineSchedule? Refit(WaitingPipelineSpec spec, PipelineBundle checkpoint,
        PipelineDevice[] devices, int count)
    {
        var job = spec.Pipeline;
        if (devices.Length == 0 || count < 1 || job.Model != checkpoint.Repository ||
            job.Revision != checkpoint.Revision || job.Runtime is not (PipelineBundle.Runtime or PipelineBundle.ComponentRuntime))
            return null;
        checkpoint = checkpoint.ForSavedOperation(job.Pipeline, job.Revision, job.Runtime);
        if (!checkpoint.SupportsAssignment(job.Pipeline, job.Runtime)) return null;
        var saved = spec.DeferredPipeline;
        var bundle = checkpoint.ForTask(job.Pipeline, job.MaxNewTokens);
        if (bundle.Layout == null) return null;
        if (saved.AssemblyItems != 0 && (saved.AssemblyItems < 1 || saved.AssemblyItems >= count ||
            saved.AssemblyItems > saved.Policy.MaxItems || saved.Windows != 1 ||
            bundle.Layout.Network.Family != PipelineFamily.Vits || job.Pipeline != "text-to-audio")) return null;
        var plan = PlanStages(bundle, saved.Sizes, saved.Requested, saved.Target, saved.Policy, job.Pipeline,
            saved.Windows, devices, job.MaxNewTokens, null, saved.Text, saved.Guidance, count);
        int stages = plan.Stages.Length;
        if (saved.Target > 0 && plan.Stages.Any(s => s.MemoryBytes > saved.Target)) return null;
        long runs = checked((long)stages * count + saved.AssemblyItems + (plan.Guidance?.PairedStages ?? 0));
        int windows = LimitWindows(stages, count, runs, saved.Windows, plan.Limits);
        // The input rows remain in SQL. Only the stage and window descriptors change.
        return new(plan.Stages, [], AssemblyStage(saved.AssemblyItems, plan.Limits), windows)
        {
            Preferences = plan.Preferences, ExecutionLimits = plan.Limits, ExtendedStreaming = plan.ExtendedStreaming, Guidance = plan.Guidance
        };
    }

    // PassageAssembly streams the PCM payload. The configured output ceiling is a disk limit.
    private static PipelineStage? AssemblyStage(int items, PipelineLimits policy) =>
        items == 0 ? null : new(0, 0, (long)policy.RuntimeMiB << 20, 0);

    private static int LimitWindows(int stages, int items, long runs, int windows, PipelineLimits policy)
    {
        if (runs > policy.MaxStageRuns)
            throw new AdmissionException(422, "The plan exceeds TaskLimits:Pipelines:MaxStageRuns.");
        if (stages < 3 || windows <= 1) return 1;
        // Only interior stages repeat. The provider determines the true number of
        // nonempty windows after tokenization or decoding.
        long perWindow = checked((long)(stages - 2) * items);
        return Math.Min(windows, checked(1 + (int)((policy.MaxStageRuns - runs) / perWindow)));
    }
}
