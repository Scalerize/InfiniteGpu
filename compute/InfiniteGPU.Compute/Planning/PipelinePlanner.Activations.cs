using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    /// <summary>The worker and scheduler derive the same grouping from the assigned interval.</summary>
    public static int CheckpointLayers(TransformerShape model, Workload job, LayerRange layers) =>
        !job.CheckpointActivations || layers.Count == 1 ? layers.Count :
            ActivationMemory.For(model, job, layers, AttentionLayout.For(model, layers).Count).GroupSize;

    private readonly record struct ActivationMemory(long Workspace, long Retained, long Scores, int GroupSize)
    {
        internal static ActivationMemory For(TransformerShape model, Workload job, LayerRange layers,
            int attention, long frameBudget = 0)
        {
            checked
            {
                long tokens = job.ChunkTokens;
                // Two additional residual normalizations each need an input and a derivative row.
                long widths = model.Residuals == null ? 8 : 12;
                long common = tokens * (widths * model.Width + 4L * model.QueryWidth) * sizeof(float);
                long peak = common + tokens * 4L * model.Expansion * sizeof(float);
                long retained = job.Training ? peak * layers.Count : 0;
                if (model.Experts is { } experts)
                    (peak, retained) = experts.ActivationBytes(model, layers, tokens, job.Training, common);
                long workspace = model.Delta is { } delta && delta.Pattern.AsSpan(layers.Start, layers.Count).Contains('r')
                    ? Math.Max(peak, delta.Workspace(model, tokens)) : peak;
                if (model.StateSpace is { } state) workspace = Math.Max(peak, state.Workspace(model, tokens));
                if (model.Delta != null) workspace += model.Delta.AuxiliaryWorkspace(model, job, layers);
                if (!job.Training) return new(workspace, 0, 0, layers.Count);

                // The tanh derivative and the softmax both retain their output for backward.
                long planes = model.Residuals?.AttentionCap == null ? 1 : job.WeightBytes == 2 ? 3 : 2;
                long scores = attention == 0 ? 0 : tokens * model.Heads * tokens * planes * sizeof(float);
                retained += scores * attention + AdapterLayout.RetainedBytes(model, layers, job.AdapterRank, tokens);
                retained += model.Delta?.TrainingBytes(model, job.ChunkTokens, layers) ??
                    model.StateSpace?.TrainingBytes(model, job.ChunkTokens, layers) ?? 0;
                if (!job.CheckpointActivations || layers.Count == 1)
                    return new(workspace, retained, scores, layers.Count);

                if (layers.Slice != null)
                {
                    // Private part inputs are already reserved in the collective buffers.
                    // The last layer stays live and is consumed before replaying earlier graphs.
                    int keep = Cluster.TensorTraining.RetainedLayers(model, job);
                    long graphs = peak * keep + scores * Math.Min(keep, attention) +
                        AdapterLayout.RetainedBytes(model, layers, job.AdapterRank, tokens, keep);
                    return new(workspace, graphs, scores, keep);
                }

                long boundary = tokens * model.StateWidth * (model.StateSpace?.FloatResidual == true ? sizeof(float) : job.WeightBytes);
                if (job.CheckpointPattern is { } pattern)
                {
                    int keep = layers.Count - 1 - pattern.AsSpan(layers.Start, layers.Count).LastIndexOf('r');
                    if (keep > 0) return new(workspace, Cost(keep), scores, keep);
                }

                // At a fixed group size the memory bound never decreases as a range
                // grows. Count every suspended boundary and just one live group graph.
                long Cost(int size)
                {
                    if (size == layers.Count) return retained;
                    long graph = peak * size + scores * Math.Min(size, attention);
                    graph += AdapterLayout.RetainedBytes(model, layers, job.AdapterRank, tokens, size);
                    graph += model.Delta?.TrainingBytes(model, job.ChunkTokens, layers, size) ??
                        model.StateSpace?.TrainingBytes(model, job.ChunkTokens, layers, size) ?? 0;
                    return graph + (layers.Count - 1) / size * boundary;
                }

                long limit = Math.Max(0, frameBudget - workspace - scores);
                if (retained <= limit) return new(workspace, retained, scores, layers.Count);
                // Beyond sqrt(N), increasing the group size can drop at most one
                // boundary and always adds at least one layer. This tail is monotone.
                int pivot = (int)Math.Ceiling(Math.Sqrt(layers.Count));
                if (limit > 0 && pivot < layers.Count && Cost(pivot) <= limit)
                {
                    int low = pivot, high = layers.Count;
                    while (low + 1 < high)
                    {
                        int middle = (low + high) / 2;
                        if (Cost(middle) <= limit) low = middle;
                        else high = middle;
                    }
                    return new(workspace, Cost(low), scores, low);
                }

                long best = retained;
                int group = layers.Count;
                for (int size = Math.Min(layers.Count - 1, pivot); size > 0; --size)
                {
                    if (peak * size >= best && limit == 0) continue;
                    long cost = Cost(size);
                    if (cost <= limit) return new(workspace, cost, scores, size);
                    if (cost < best) (best, group) = (cost, size);
                }
                return new(workspace, best, scores, group);
            }
        }
    }
}
