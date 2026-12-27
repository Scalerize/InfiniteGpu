using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using Rotation = InfiniteGPU.Pipelines.Diffusion.CoupledAttention.Rotation;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Joint denoising with two latent clocks and a shared text tower.
/// Only the recurrent state survives a solver step.</summary>
internal sealed class CoupledDenoiser(ModelWeights weights, AudioVideoTransformer config, int tile, CancellationToken ct)
{
    internal sealed record Positions(Rotation Linear, Rotation Dense, AlignedAudioBlocks Audio);
    private readonly CoupledAttention _attention = new(weights, config, tile, ct);

    internal Positions Prepare(int frames, int height, int width, int temporalScale, int fps, int samples)
    {
        if (frames is < 1 or > 1024 || height is < 1 or > 1024 || width is < 1 or > 1024)
            throw new InvalidDataException("A video dimension is outside the rotary table.");
        Rotation Grid(int dimension) => Rotation.FromAngles(VideoAttention.Grid(frames, height, width, dimension));
        var sound = (arange(samples, dtype: ScalarType.Float32) + 0.5) / AudioVideoTransformer.TokensPerSecond;
        var centers = (arange(frames, dtype: ScalarType.Float32) * temporalScale - (temporalScale - 1) * 0.5)
            .clamp_min(0).div_(fps);
        var visual = centers.unsqueeze(1).expand(frames, height * width).reshape(-1);
        return new(Grid(config.HeadWidth), Grid(checked(2 * config.HeadWidth)),
            new(weights, _attention, _attention.Time(sound), _attention.Time(visual)));
    }

    internal LatentStreams Context(Tensor features)
    {
        using var scope = NewDisposeScope();
        var layers = features.reshape(1, features.size(1), AudioVideoTransformer.Captures, -1);
        var normalized = DecoderBlock.Normalize(layers, null, 1e-6).flatten(2);
        normalized.mul_(Math.Sqrt((double)config.Width / features.size(2)));
        var projected = weights.Linear(normalized, "video.text_conditioning_projection.projection");
        var hidden = Neural.Activate(weights.Linear(projected, "video.y_embedder.y_proj.fc1"), "gelu_new");
        var visual = weights.Normalize(weights.Linear(hidden, "video.y_embedder.y_proj.fc2"),
            "video.attention_y_norm", true, 1e-5);
        var sound = weights.Linear(weights.Normalize(features, "audio.y_norm", true, config.AudioEpsilon), "audio.y_proj");
        return new LatentStreams(visual, sound).Move();
    }

    internal LatentStreams Predict(LatentStreams current, float videoTime, float audioTime, LatentStreams text,
        Positions positions)
    {
        using var scope = NewDisposeScope();
        var depth = new DepthAttention(weights);
        depth.Start(weights.Convolve(current.Video, "video.x_embedder.proj", [1, 1, 1], [0, 0, 0])
            .flatten(2).transpose(1, 2).contiguous());
        var time = DiffusionBlocks.TimeFeatures(tensor((float)(int)(videoTime * 1000)), 256);
        var embedding = weights.Linear(weights.Linear(time, "video.t_embedder.mlp.0").silu_(), "video.t_embedder.mlp.2");
        var projected = weights.Linear(nn.functional.silu(embedding), "video.t_block.1").view(1, 6, -1);
        var sound = weights.Linear(current.Audio, "audio.x_embedder");
        var signals = positions.Audio.At(audioTime, videoTime);
        for (int i = 0; i < config.Layers; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var layer = NewDisposeScope();
            string root = $"video.blocks.{i}.";
            var gates = (projected + weights[root + "scale_shift_table"]).unbind(1);
            var input = depth.Read("attn_proj");
            bool dense = config.DenseAttention(i);
            var delta = _attention.Visual(Modulate(input, gates, 0), root + "attn.",
                dense ? positions.Dense : positions.Linear, dense).mul_(gates[2]);
            delta.add_(_attention.Text(input + delta, text.Video, root + "cross_attn."));
            positions.Audio.Update(i, sound, text.Audio, input, delta, signals);
            depth.Add(delta);
            var feed = depth.Read("mlp_proj");
            for (long start = 0; start < feed.size(1); start += tile)
            {
                ct.ThrowIfCancellationRequested();
                using var batch = NewDisposeScope();
                var rows = feed.narrow(1, start, Math.Min(tile, feed.size(1) - start));
                rows.copy_(weights.Gated(Modulate(rows, gates, 3), root + "mlp.", "silu").mul_(gates[5]));
            }
            depth.Add(feed);
            if ((i + 1) % AudioVideoTransformer.ResidualGroup == 0) depth.Complete();
        }
        depth.Complete();
        var final = (weights["video.final_layer.scale_shift_table"] + embedding.unsqueeze(1)).unbind(1);
        var visual = weights.Linear(Modulate(depth.Read("final_proj"), final, 0), "video.final_layer.linear")
            .transpose(1, 2).reshape(current.Video.shape);
        var audio = weights.Linear(nn.functional.layer_norm(sound, [config.AudioWidth], eps: 1e-5), "audio.proj_out");
        return new LatentStreams(visual, audio).Move();
    }

    private static Tensor Modulate(Tensor x, Tensor[] factors, int offset) =>
        nn.functional.layer_norm(x, [x.size(-1)], eps: 1e-6).mul_(1 + factors[offset + 1]).add_(factors[offset]);
}
