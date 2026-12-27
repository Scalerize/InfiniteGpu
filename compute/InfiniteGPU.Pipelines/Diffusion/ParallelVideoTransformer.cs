using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed class ParallelVideoTransformer(ModelWeights weights, ParallelVideoSettings config,
    int tile, CancellationToken ct)
{
    internal Tensor Prepare(Tensor prompt)
    {
        const double epsilon = 1e-5;
        using var scope = NewDisposeScope();
        var state = weights.Linear(weights.Normalize(prompt, "context_embedder.0", true, epsilon), "context_embedder.1");
        int heads = config.NumAttentionHeads;
        for (int i = 0; i < config.NumRefinerLayers; ++i)
        {
            ct.ThrowIfCancellationRequested();
            using var layer = NewDisposeScope();
            string root = $"context_refiner.{i}.";
            var input = weights.Normalize(state, root + "norm1", true, epsilon);
            var (q, k, v) = weights.Triple(input, root + "attn.to_q", root + "attn.to_k", root + "attn.to_v");
            Tensor Norm(Tensor tensor, string name) =>
                weights.Normalize(tensor.view(1, -1, heads, config.AttentionHeadDim),
                    root + "attn.norm_" + name, true, epsilon).view(tensor.shape);
            var attended = VideoAttention.Apply(Norm(q, "q"), Norm(k, "k"), v, heads, tile, ct);
            state.add_(weights.Linear(attended, root + "attn.to_out.0"));
            for (long offset = 0; offset < state.size(1); offset += tile)
            {
                ct.ThrowIfCancellationRequested();
                using var batch = NewDisposeScope();
                var part = state.narrow(1, offset, Math.Min(tile, state.size(1) - offset));
                var normalized = weights.Normalize(part, root + "norm2", true, epsilon);
                var pair = weights.Linear(normalized, root + "ff.net.0.proj").chunk(2, -1);
                part.add_(weights.Linear(pair[0] * nn.functional.silu(pair[1]), root + "ff.net.2"));
            }
        }
        return state.add_(weights["context_type_embedding"]).MoveToOuterDisposeScope();
    }

    internal Tensor Predict(Tensor latent, Tensor condition, Tensor text, ParallelSampler.Step step,
        SparseVideoAttention routing)
    {
        using var scope = NewDisposeScope();
        int patchHeight = config.PatchSize[1], patchWidth = config.PatchSize[2];
        long frames = latent.size(2), height = latent.size(3) / patchHeight, width = latent.size(4) / patchWidth;
        var angles = weights.Cached("rope", () =>
            VideoAttention.Angles(arange(frames, dtype: ScalarType.Float32).mul_(config.RopeTemporalScale),
                arange(height, dtype: ScalarType.Float32), arange(width, dtype: ScalarType.Float32),
                config.RopeAxesDim, config.RopeTheta));
        var cosine = weights.Cached("rope.cos", angles.cos);
        var sine = weights.Cached("rope.sin", angles.sin);
        var position = DiffusionBlocks.TimeFeatures(tensor(step.Timestep), 256);
        var activation = nn.functional.silu(DiffusionBlocks.Embed(weights, position, "time_embedder"));
        var image = weights.Convolve(cat([latent, condition], 1), "x_embedder",
            [1, patchHeight, patchWidth], [0, 0, 0]).flatten(2).transpose(1, 2);
        var context = text.clone();
        var joint = new VisualLanguageBlock(weights, config.NumAttentionHeads, config.AttentionHeadDim,
            tile, ct, routing);
        for (int i = 0; i < config.NumLayers; ++i)
        {
            ct.ThrowIfCancellationRequested();
            joint.Apply(image, context, activation, $"transformer_blocks.{i}.", cosine, sine);
        }
        var last = weights.Linear(activation, "norm_out.linear").chunk(2, -1);
        var normalized = VisualLanguageBlock.Modulate(image, last[1], last[0]);
        int rows = checked(config.OutChannels * patchHeight * patchWidth);
        return ParallelSampler.Project(weights, normalized, rows, step)
            .reshape(1, frames, height, width, config.OutChannels, patchHeight, patchWidth)
            .permute(0, 4, 1, 2, 5, 3, 6).reshape(latent.shape).MoveToOuterDisposeScope();
    }
}
