using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Diffusion;

internal static class DenoiserStage
{
    // Bind before a projection can enter the attention cache or a fusion group.
    // Switching experts creates another scope, with only its own deltas applied.
    internal static ModelWeights DenoiserWeights(this StageContext stage, string role = "transformer",
        bool sequential = false, bool directPixels = false, string? reversed = null, DenoisingPlan? plan = null)
    {
        var weights = stage.Weights.Component(role, stage.MultiBlockStage || sequential);
        try
        {
            var adapter = plan == null ? stage.Limits.Adapter : plan.LocalAdapter(weights.Slices, stage.Limits.Adapter);
            weights.BindAdapter(adapter, stage.Limits.PrefillChunkTokens, directPixels, reversed);
            return weights;
        }
        catch
        {
            weights.Dispose();
            throw;
        }
    }
}
