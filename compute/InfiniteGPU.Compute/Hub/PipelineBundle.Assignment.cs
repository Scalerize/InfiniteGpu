using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial record PipelineBundle
{
    /// <summary>A reloaded operation and the negotiated runtime must both still match.</summary>
    public bool SupportsAssignment(string task, string runtime) => runtime == RequiredRuntime && Supports(task);

    /// <summary>Derive placement from the selected operation, without changing
    /// the cache identity or requiring newer PCs for sibling operations.</summary>
    public PipelineBundle ForOperation(string task) => ForOperation(task, false);

    private PipelineBundle ForOperation(string task, bool replayV1) =>
        !RequiresComponentRuntime && Program?.ComponentTasks.Any(t =>
            t.Name == task && (!replayV1 || !t.CanReplayV1)) == true
            ? this with { RequiresComponentRuntime = true } : this;

    /// <summary>Used only after a persisted server definition or assignment
    /// has selected its exact operation and immutable checkpoint.</summary>
    public PipelineBundle ForSavedOperation(string task, string revision, string? runtime = null)
    {
        if (runtime is not (null or Runtime or ComponentRuntime) || !HubRevision.ValidCommit(revision) ||
            !string.Equals(revision, Revision, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This operation belongs to a different checkpoint revision.");
        var selected = ForOperation(task, replayV1: runtime == Runtime);
        if (runtime == ComponentRuntime || Program is not { } program || program.Supports(task) ||
            !program.ReplayOnly.Contains(task, StringComparer.Ordinal)) return selected;
        return selected with { Program = program with { Tasks = [task], ReplayOnly = [] } };
    }

    /// <summary>A pending feature extraction may have been scheduled with the
    /// complete head. Match the exact pinned layout, never an arbitrary prefix.</summary>
    public PipelineBundle ForAssignment(string task, int maxNewTokens, int? plannedBlocks) =>
        ForAssignment(task, maxNewTokens, plannedBlocks, null);

    public PipelineBundle ForAssignment(string task, int maxNewTokens, int? plannedBlocks, string? runtime)
    {
        var selected = runtime == null ? ForOperation(task) : ForSavedOperation(task, Revision, runtime);
        var current = selected.ForTask(task, maxNewTokens);
        if (plannedBlocks == null || current.Network?.Blocks == plannedBlocks) return current;
        if (current.RequiresComponentRuntime && current.Supports(task) && current.Layout is { } layout &&
            current.Network?.Denoising is { ExpertPartitionVersion: DenoisingStack.ExpertVersion } path &&
            plannedBlocks == path.Blocks - 1)
        {
            var legacy = SingleDenoiser(layout);
            return current with
            {
                Network = legacy.Network, Layout = legacy,
                Paths = current.Paths?.ToDictionary(kv => kv.Key, kv => SingleDenoiser(kv.Value))
            };
        }
        if (Network is { } full && full.Blocks == plannedBlocks && current.Network is { } encoder &&
            encoder.Blocks < full.Blocks && (task switch
            {
                "image-feature-extraction" => encoder.RemovedImageHead == full.Blocks - 1,
                "video-feature-extraction" => full.PatchVideo is { Classes: > 0 } video &&
                    encoder.PatchVideo == video.Features(),
                "feature-extraction" or "sentence-similarity" => full.SequenceTables is { EncoderOnly: false } tables &&
                    encoder.SequenceTables == (tables with { EncoderOnly = true }),
                _ => false
            }))
            return this;
        throw new InvalidDataException("Stage layout does not match the pinned model and task.");
    }

    internal PipelineBundle WithGuidance(GuidanceGeometry profile)
    {
        if (Layout is not { } current) throw new InvalidDataException("A guidance pair requires a diffusion graph.");
        return this with
        {
            Layout = Attach(current),
            Paths = Paths?.ToDictionary(kv => kv.Key, kv => Attach(kv.Value))
        };

        PipelineLayout Attach(PipelineLayout layout) => layout.Diffusion is { Denoising.TextSections: true } source
            ? layout with { Diffusion = source with { Guidance = profile } } : layout;
    }

    private static PipelineLayout SingleDenoiser(PipelineLayout layout)
    {
        if (layout.Diffusion is not { Denoising: { ExpertPartitionVersion: DenoisingStack.ExpertVersion } path } geometry ||
            layout.Blocks.Length != path.Blocks || layout.Network.Denoising?.LastDenoise != path.LastDenoise)
            throw new InvalidDataException("This checkpoint cannot replay a single denoising stage.");
        var route = path with
        {
            ExpertPartitionVersion = null, HighNoiseFactors = 0, LowNoiseFactors = 0, TextSections = false
        };
        int first = path.Denoise, second = path.LastDenoise;
        int Previous(int block) => block < second ? block : block - 1;
        return layout with
        {
            Network = layout.Network with { Denoising = route, Layers = route.Blocks - 2 },
            Diffusion = geometry with { Denoising = route, Guidance = null }, Sections = null,
            Blocks = [.. layout.Blocks[..first], layout.Blocks[first] + layout.Blocks[second], .. layout.Blocks[(second + 1)..]],
            Matrices = layout.Matrices.Select(m => m with { Block = Previous(m.Block) }).Distinct().ToArray(),
            Projections = layout.Projections.Select(p => p with { Block = Previous(p.Block) }).ToArray()
        };
    }
}
