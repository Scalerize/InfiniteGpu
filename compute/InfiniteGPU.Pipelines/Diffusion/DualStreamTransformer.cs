using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using Approximate = TorchSharp.Modules.GELU.Approximate;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Separate image and text projections followed by shared projections.
/// Only image tokens receive the 3-D rotation, including in the shared blocks.</summary>
internal sealed class DualStreamTransformer(ModelWeights weights, DualStreamSettings config, int tile, CancellationToken ct)
{
    private readonly VisualLanguageBlock _joint = new(weights, config.NumAttentionHeads, config.AttentionHeadDim, tile, ct);
    private const double Epsilon = 1e-6;
    private const string Context = "context_embedder.";
    private const string Conditioning = "time_text_embed.";

    internal Tensor Predict(Tensor latent, float time, Tensor text, Tensor pooled, float guidance, int branch = 0)
    {
        using var scope = NewDisposeScope();
        int patch = config.PatchSize;
        if (tile < 1 || patch < 1 || latent.size(3) % patch != 0 || latent.size(4) % patch != 0)
            throw new InvalidDataException("Incompatible dual-stream patch dimensions.");
        long frames = latent.size(2), height = latent.size(3) / patch, width = latent.size(4) / patch;
        var angles = weights.Cached("rope", () => VideoAttention.Angles(arange(frames, dtype: ScalarType.Float32),
            arange(height, dtype: ScalarType.Float32), arange(width, dtype: ScalarType.Float32),
            config.RopeAxesDim, config.RopeTheta));
        var cosine = weights.Cached("rope.cos", angles.cos);
        var sine = weights.Cached("rope.sin", angles.sin);
        var position = DiffusionBlocks.TimeFeatures(tensor(time), 256);
        var activation = Activate(position, pooled, guidance);
        if (config.Glyph)
        {
            // The T2V task declares empty reference latents and an all-zero mask.
            var shape = latent.shape;
            shape[1]++;
            latent = cat([latent, zeros(shape, dtype: latent.dtype)], 1);
        }
        var image = weights.Convolve(latent, "x_embedder.proj", [1, patch, patch], [0, 0, 0])
            .flatten(2).transpose(1, 2);
        var context = Refine(text, position, branch);
        if (config.Glyph) context = CombineContext(context, pooled, branch);
        for (int i = 0; i < config.NumLayers; ++i)
        {
            ct.ThrowIfCancellationRequested();
            _joint.Apply(image, context, activation, $"transformer_blocks.{i}.", cosine, sine);
        }
        var state = config.NumSingleLayers == 0 ? image : cat([image, context], 1);
        for (int i = 0; i < config.NumSingleLayers; ++i)
        {
            ct.ThrowIfCancellationRequested();
            SingleBlock(state, image.size(1), activation, $"single_transformer_blocks.{i}.", cosine, sine);
        }

        var last = weights.Linear(activation, "norm_out.linear").chunk(2, -1);
        int shift = config.NativeShiftFirst ? 0 : 1;
        var adapted = VisualLanguageBlock.Modulate(state.narrow(1, 0, image.size(1)), last[shift], last[1 - shift]);
        return weights.Linear(adapted, "proj_out")
            .reshape(1, frames, height, width, config.OutChannels, patch, patch)
            .permute(0, 4, 1, 2, 5, 3, 6).reshape(1, config.OutChannels, frames, height * patch, width * patch)
            .MoveToOuterDisposeScope();
    }

    private Tensor Activate(Tensor position, Tensor pooled, float guidance)
    {
        if (config.Glyph)
            return DiffusionBlocks.Embed(weights, position, "time_embed.timestep_embedder").silu_();
        var clock = DiffusionBlocks.Embed(weights, position, Conditioning + "timestep_embedder");
        var strength = weights.Cached("guidance", () => DiffusionBlocks.Embed(weights,
            DiffusionBlocks.TimeFeatures(tensor(guidance * 1000), 256), Conditioning + "guidance_embedder"));
        var summary = weights.Cached("pooled", () => DiffusionBlocks.Embed(weights, pooled, Conditioning + "text_embedder"));
        return nn.functional.silu(clock + strength + summary);
    }

    private Tensor CombineContext(Tensor text, Tensor glyph, int branch)
    {
        // Only valid keys participate. Removing fully masked rows preserves each
        // live attention result and avoids projecting 729 masked image tokens.
        var types = weights["cond_type_embed.weight"];
        text.add_(types.select(0, 0));
        if (glyph.size(1) == 1) return text;
        var features = weights.Cached($"glyph.{branch}", () =>
        {
            const string root = "context_embedder_2.";
            var input = weights.Norm(glyph, root + "norm", 1e-5);
            var first = weights.Linear(input, root + "linear_1").gelu();
            var second = weights.Linear(first, root + "linear_2").gelu();
            return weights.Linear(second, root + "linear_3").add_(types.select(0, 1));
        });
        return cat([features, text], 1);
    }

    private Tensor Refine(Tensor text, Tensor position, int branch)
    {
        using var scope = NewDisposeScope();
        var clock = DiffusionBlocks.Embed(weights, position, Context + Conditioning + "timestep_embedder");
        var summary = weights.Cached($"refiner.summary.{branch}", () =>
            DiffusionBlocks.Embed(weights, text.mean([1L]), Context + Conditioning + "text_embedder"));
        var activation = nn.functional.silu(clock + summary);
        var state = weights.Linear(text, Context + "proj_in");
        for (int i = 0; i < config.NumRefinerLayers; ++i)
        {
            using var layer = NewDisposeScope();
            ct.ThrowIfCancellationRequested();
            string root = $"{Context}token_refiner.refiner_blocks.{i}.";
            var gates = weights.Linear(activation, root + "norm_out.linear").chunk(2, -1);
            var input = weights.Norm(state, root + "norm1", Epsilon);
            var (q, k, v) = weights.Triple(input, root + "attn.to_q", root + "attn.to_k", root + "attn.to_v");
            var attended = VideoAttention.Apply(q, k, v, config.NumAttentionHeads, tile, ct);
            state.add_(weights.Linear(attended, root + "attn.to_out.0").mul_(gates[0]));
            var feed = weights.Norm(state, root + "norm2", Epsilon);
            var expanded = nn.functional.silu(weights.Linear(feed, root + "ff.net.0.proj"));
            state.add_(weights.Linear(expanded, root + "ff.net.2").mul_(gates[1]));
        }
        return state.MoveToOuterDisposeScope();
    }

    private void SingleBlock(Tensor state, long patches, Tensor activation, string root, Tensor cosine, Tensor sine)
    {
        using var scope = NewDisposeScope();
        var scales = weights.Linear(activation, root + "norm.linear").chunk(3, -1);
        var normalized = VisualLanguageBlock.Modulate(state, scales[0], scales[1]);
        var attended = _joint.Attention(normalized, null, patches, root + "attn.", cosine, sine);
        for (long first = 0; first < state.size(1); first += tile)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long count = Math.Min(tile, state.size(1) - first);
            var expanded = weights.Linear(normalized.narrow(1, first, count), root + "proj_mlp").gelu(Approximate.tanh);
            var mixed = cat([attended.narrow(1, first, count), expanded], -1);
            state.narrow(1, first, count).add_(weights.Linear(mixed, root + "proj_out").mul_(scales[2]));
        }
    }
}
