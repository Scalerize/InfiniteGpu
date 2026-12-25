using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Temporal convolutions see only earlier frames. The first latent expands to a single frame.</summary>
internal sealed partial class WanAutoencoder(ModelWeights weights, WanAutoencoderConfig config, CancellationToken ct,
    int tile = int.MaxValue)
{
    private Tensor Spatial(Tensor input, string key, int stride = 1, int padding = 0) =>
        nn.functional.conv2d(input, weights[key + ".weight"], weights.Optional(key + ".bias"),
            [stride, stride], [padding, padding]);

    private Tensor Norm(Tensor input, string name)
    {
        using var scope = NewDisposeScope();
        var energy = input.square().sum(1, keepdim: true).sqrt_().clamp_min_(1e-12);
        return input.mul(Math.Sqrt(input.size(1)) / energy).mul_(weights[name + ".gamma"]).MoveToOuterDisposeScope();
    }

    private Tensor Residual(Tensor input, string name)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        var skip = weights.Has(name + ".conv_shortcut.weight") ? Conv(input, name + ".conv_shortcut") : input;
        var h = Conv(input, name + ".conv1", name + ".norm1");
        return Conv(h, name + ".conv2", name + ".norm2").add_(skip).MoveToOuterDisposeScope();
    }

    private static Tensor Frames(Tensor x) => x.transpose(1, 2).flatten(0, 1);
    private static Tensor Volume(Tensor x, long count) => x.reshape(-1, count, x.size(1), x.size(2), x.size(3)).transpose(1, 2);

    private Tensor Middle(Tensor input, string root)
    {
        using var scope = NewDisposeScope();
        string key = root + ".mid_block.";
        var h = Residual(input, key + "resnets.0");
        var x = Frames(h);
        string attention = key + "attentions.0.";
        var qkv = Spatial(Norm(x, attention + "norm"), attention + "to_qkv").flatten(2).transpose(1, 2).chunk(3, -1);
        var mixed = Neural.AttentionRows(qkv[0], qkv[1], qkv[2], 1, tile, ct).transpose(1, 2).reshape(x.shape);
        var sum = h + Volume(Spatial(mixed, attention + "proj"), h.size(2));
        return Residual(sum, key + "resnets.1").MoveToOuterDisposeScope();
    }

    private static Tensor Average(Tensor skip, long channels, int time, int scale)
    {
        long frames = skip.size(2);
        int pad = (time - (int)(frames % time)) % time;
        var x = pad == 0 ? skip : nn.functional.pad(skip, new long[] { 0, 0, 0, 0, pad, 0 });
        long h = x.size(3) / scale, w = x.size(4) / scale, f = x.size(2) / time;
        return x.reshape(x.size(0), x.size(1), f, time, h, scale, w, scale)
            .permute(0, 1, 3, 5, 7, 2, 4, 6).reshape(x.size(0), channels, -1, f, h, w).mean([2]);
    }

    private Tensor Down(Tensor input, int i, bool grouped)
    {
        using var scope = NewDisposeScope();
        string sampler = VideoEncoder.Sampler(i, config.NumResBlocks, grouped);
        var h = input;
        for (int j = 0; j < config.NumResBlocks; j++)
        {
            var next = Residual(h, VideoEncoder.Residual(i, j, config.NumResBlocks, grouped));
            if (j != 0) h.Dispose();
            h = next;
        }
        int scale = weights.Has(sampler + ".resample.1.weight") ? 2 : 1;
        int time = weights.Has(sampler + ".time_conv.weight") ? 2 : 1;
        if (scale == 2)
        {
            var padded = nn.functional.pad(Frames(h), new long[] { 0, 1, 0, 1 });
            h = Volume(Spatial(padded, sampler + ".resample.1", stride: 2), h.size(2));
        }
        // Only the first frame is supplied by the image-to-video conditioner.
        if (config.IsResidual) h.add_(Average(input, h.size(1), time, scale));
        return h.MoveToOuterDisposeScope();
    }

    private Tensor Up(Tensor input, int i)
    {
        using var scope = NewDisposeScope();
        string root = $"decoder.up_blocks.{i}.";
        var h = input;
        for (int j = 0; j <= config.NumResBlocks; j++)
        {
            var next = Residual(h, root + $"resnets.{j}");
            if (j != 0) h.Dispose();
            h = next;
        }
        string up = root + (config.IsResidual ? "upsampler." : "upsamplers.0.");
        if (!weights.Has(up + "resample.1.weight")) return h.MoveToOuterDisposeScope();
        int time = weights.Has(up + "time_conv.weight") ? 2 : 1;
        if (time == 2 && h.size(2) > 1) h = ExpandTime(h, up + "time_conv");
        var result = Expand(h, up + "resample.1");
        h.Dispose();
        if (config.IsResidual) VolumeShortcut.Add(result, input, time, ct);
        return result.MoveToOuterDisposeScope();
    }

    private Tensor ExpandTime(Tensor input, string name)
    {
        using var scope = NewDisposeScope();
        var rest = Conv(input.narrow(2, 1, input.size(2) - 1), name);
        var sequence = rest.reshape(input.size(0), 2, input.size(1), -1, input.size(3), input.size(4))
            .permute(0, 2, 3, 1, 4, 5).flatten(2, 3);
        var expanded = cat([input.narrow(2, 0, 1), sequence], 2);
        input.Dispose();
        return expanded.MoveToOuterDisposeScope();
    }

    private Tensor Statistics(float[] values)
    {
        if (values.Length != config.ZDim) throw new InvalidDataException("Incorrect VAE channel statistics.");
        return tensor(values).reshape(1, -1, 1, 1, 1);
    }

    internal Tensor Encode(Tensor frame)
    {
        if (frame.size(2) != 1) throw new InvalidDataException("Expected a single conditioning frame.");
        using var scope = NewDisposeScope();
        int p = config.PatchSize ?? 1;
        long h = frame.size(3) / p, w = frame.size(4) / p;
        var patches = frame.reshape(1, 3, 1, h, p, w, p).permute(0, 1, 6, 4, 2, 3, 5)
            .reshape(1, 3 * p * p, 1, h, w);
        var hidden = Conv(patches, "encoder.conv_in");
        bool grouped = weights.Has(VideoEncoder.Residual(0, 0, 1, true) + ".conv1.weight") ||
            weights.Has(VideoEncoder.Sampler(0, 0, true) + ".resample.1.weight");
        for (int i = 0; i < config.DimMult.Length; i++)
        {
            var next = Down(hidden, i, grouped);
            hidden.Dispose();
            hidden = next;
        }
        var middle = Middle(hidden, "encoder");
        var moments = Conv(middle, "encoder.conv_out", "encoder.norm_out");
        var mean = Conv(moments, "quant_conv").narrow(1, 0, config.ZDim);
        return ((mean - Statistics(config.LatentsMean)) / Statistics(config.LatentsStd)).MoveToOuterDisposeScope();
    }

    internal Tensor DecodeBlock(Tensor input, int index)
    {
        using var scope = NewDisposeScope();
        if (index == 0)
        {
            var rescaled = input * Statistics(config.LatentsStd) + Statistics(config.LatentsMean);
            return Middle(Conv(Conv(rescaled, "post_quant_conv"), "decoder.conv_in"), "decoder").MoveToOuterDisposeScope();
        }
        if (index > 0 && index <= config.DimMult.Length) return Up(input, index - 1).MoveToOuterDisposeScope();
        if (index != config.DimMult.Length + 1) throw new ArgumentOutOfRangeException(nameof(index));
        int p = config.PatchSize ?? 1;
        var image = Conv(input, "decoder.conv_out", "decoder.norm_out");
        long f = image.size(2), h = image.size(3), w = image.size(4);
        return image.reshape(1, 3, p, p, f, h, w).permute(0, 1, 4, 5, 3, 6, 2)
            .reshape(1, 3, f, h * p, w * p).MoveToOuterDisposeScope();
    }
}
