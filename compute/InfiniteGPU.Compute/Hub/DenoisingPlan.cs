using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Verified text geometry and the assigned attention heads or feed-forward channels.</summary>
public sealed record PromptProjection(TensorSection Section, int Heads, int Width, int Expansion, int HeadWidth);

/// <summary>Local component routing proof generated after validating a lease.
/// It is never a repository resource and is absent on older, single-stage leases.</summary>
public sealed record DenoisingPlan(int Version, int Blocks, int First, int Last, double? Boundary,
    int Start, int End, int Factors, bool Adapted)
{
    public const string Name = "denoising_plan.json";

    public PromptProjection? Prompt { get; init; }

    internal static PipelineFile For(DenoisingStack path, LayerRange range, PipelineLayout? layout)
    {
        int factors = checked((Includes(path.Denoise) ? path.HighNoiseFactors : 0) +
            (Includes(path.LastDenoise) ? path.LowNoiseFactors : 0));
        PromptProjection? prompt = null;
        if (range.Section is { } section)
        {
            if (!path.TextSections || layout == null || range.Start <= 0 || range.End > path.Denoise)
                throw new InvalidDataException("A video tensor section requires a verified prompt layer.");
            _ = layout.TensorBytes(range.Start, section);
            prompt = new(section, path.TextHeads, path.TextWidth, path.TextExpansion, layout.TensorHeadWidth(range.Start));
        }
        return ComponentCheckpoint.Describe(Name, new DenoisingPlan(path.ExpertPartitionVersion ?? DenoisingStack.ExpertVersion,
            path.Blocks, path.Denoise, path.LastDenoise, path.ExpertBoundary, range.Start, range.End,
            factors, path.AdapterWorkspace > 0) { Prompt = prompt });

        bool Includes(int index) => range.Start <= index && index < range.End;
    }

    public PipelineAdapter? LocalAdapter(IReadOnlyCollection<WeightSlice> tensors, PipelineAdapter? choice)
    {
        var factors = tensors.Where(w => LowRankProjection.IsFactor(w.Name)).ToArray();
        if (Adapted != (choice != null) || Factors != factors.Length || Factors > 0 && !Adapted)
            throw new InvalidDataException("The phase received different adapter factors than its assignment.");
        if (Factors == 0) return null;
        // A global alpha is used only for pairs lacking a scalar. An expert
        // whose factors all carry alpha has no need for the global fallback.
        int scalars = factors.Count(t => t.Name.EndsWith(".alpha", StringComparison.Ordinal));
        return Factors == 3 * scalars ? choice! with { Alpha = null } : choice;
    }
}
