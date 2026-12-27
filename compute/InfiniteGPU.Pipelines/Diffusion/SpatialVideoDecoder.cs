using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Chunk-local spatial group normalization and a two-frame causal history
/// per temporal convolution. Each history owns its planes, never an entire input volume.</summary>
internal sealed class SpatialVideoDecoder(ModelWeights weights, SpatialDecoderSettings config,
    CancellationToken ct) : IDisposable
{
    private readonly Dictionary<string, Tensor> _history = new(StringComparer.Ordinal);

    internal Tensor Decode(Tensor latents, RenderSize size)
    {
        using var scope = NewDisposeScope();
        int frames = checked((int)latents.size(2));
        int stride = JointVideo.ChunkFrames;
        int written = 0;
        var pixels = empty([1, 3, size.Frames, size.Height, size.Width]);
        for (int first = 0; first < frames;)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int rows = first == 0 ? Math.Min(frames, stride + frames % stride) : stride;
            var input = latents.narrow(2, first, rows) / config.ScalingFactor;
            var video = DecodeChunk(input, first + rows < frames);
            // Even latent counts produce an extra tail of up to three decoded frames.
            int count = Math.Min(checked((int)video.size(2)), size.Frames - written);
            pixels.narrow(2, written, count).copy_(video.narrow(2, 0, count));
            written += count;
            first += rows;
        }
        if (written != size.Frames) throw new InvalidDataException("Incomplete spatial decoder output.");
        return pixels.MoveToOuterDisposeScope();
    }

    private Tensor DecodeChunk(Tensor source, bool retain)
    {
        var state = Causal(source, "decoder.conv_in.conv", retain);
        var context = source.alias();
        void Replace(Tensor next)
        {
            state.Dispose();
            state = next;
        }
        for (int i = 0; i < 2; ++i) Replace(Residual(state, context, $"decoder.mid_block.resnets.{i}.", retain));
        for (int level = 0; level < config.BlockOutChannels.Length; ++level)
        {
            string key = $"decoder.up_blocks.{level}.";
            for (int i = 0; i <= config.LayersPerBlock; ++i)
                Replace(Residual(state, context, $"{key}resnets.{i}.", retain));
            if (level == config.BlockOutChannels.Length - 1) break;
            Replace(Upsample(state, key + "upsamplers.0.conv", level < 2));
            context.Dispose();
            context = VideoConvolution.Resize(source, state.size(2), state.size(3), state.size(4));
        }
        return Causal(Normalize(state, context, "decoder.norm_out."), "decoder.conv_out.conv", retain);
    }

    private Tensor Residual(Tensor input, Tensor context, string path, bool retain)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        var hidden = Causal(Normalize(input, context, path + "norm1."), path + "conv1.conv", retain);
        var result = Causal(Normalize(hidden, context, path + "norm2."), path + "conv2.conv", retain);
        var skip = input.size(1) == result.size(1) ? input : Pointwise(input, path + "conv_shortcut");
        return result.add_(skip).MoveToOuterDisposeScope();
    }

    private Tensor Normalize(Tensor state, Tensor context, string path)
    {
        using var scope = NewDisposeScope();
        var normalized = nn.functional.group_norm(state, config.NormNumGroups, weights[path + "norm_layer.weight"],
            weights[path + "norm_layer.bias"], 1e-6);
        normalized.mul_(Pointwise(context, path + "conv_y.conv")).add_(Pointwise(context, path + "conv_b.conv"));
        return nn.functional.silu(normalized).MoveToOuterDisposeScope();
    }

    private Tensor Pointwise(Tensor x, string path) => weights.Convolve(x, path, [1, 1, 1], [0, 0, 0]);

    private Tensor Causal(Tensor x, string path, bool retain)
    {
        using var scope = NewDisposeScope();
        using var history = _history.Remove(path, out var saved) ? saved : x.narrow(2, 0, 1).expand(-1, -1, 2, -1, -1);
        var joined = cat([history, x], 2);
        if (retain) _history.Add(path, joined.narrow(2, joined.size(2) - 2, 2).clone().DetachFromDisposeScope());
        return weights.Convolve(joined, path, [1, 1, 1], [0, 1, 1]).MoveToOuterDisposeScope();
    }

    private Tensor Upsample(Tensor x, string path, bool temporal)
    {
        using var scope = NewDisposeScope();
        long frames = temporal ? 2 * x.size(2) - x.size(2) % 2 : x.size(2);
        var scaled = VideoConvolution.Resize(x, frames, 2 * x.size(3), 2 * x.size(4));
        var projected = weights.Convolve(scaled.squeeze(0).transpose(0, 1), path, [1, 1], [1, 1]);
        return projected.transpose(0, 1).unsqueeze(0).MoveToOuterDisposeScope();
    }

    public void Dispose()
    {
        foreach (var history in _history.Values) history.Dispose();
        _history.Clear();
    }
}
