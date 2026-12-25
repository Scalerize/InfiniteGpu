using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed record StableVaeConfig
{
    public required int[] BlockOutChannels { get; init; }
    public int LatentChannels { get; init; } = 4;
    public int LayersPerBlock { get; init; } = 1;
    public int NormNumGroups { get; init; } = 32;
    public double ScalingFactor { get; init; } = 0.18215;
    public double? ShiftFactor { get; init; }
    public int SpatialScale => BlockOutChannels.Length is > 0 and < 32 ? 1 << (BlockOutChannels.Length - 1)
        : throw new InvalidDataException("Invalid VAE resolution hierarchy.");
}

internal sealed class StableAutoencoder(ModelWeights weights, StableVaeConfig config, int frames, CancellationToken ct)
{
    private readonly DiffusionBlocks _blocks = new(weights, config.NormNumGroups, 1e-6, frames, ct);

    internal (Tensor Mean, Tensor LogVariance) Encode(Tensor image)
    {
        using var scope = NewDisposeScope();
        var hidden = _blocks.Conv(image, "encoder.conv_in");
        for (int i = 0; i < config.BlockOutChannels.Length; i++)
        {
            using var block = NewDisposeScope();
            string root = $"encoder.down_blocks.{i}";
            var current = hidden;
            for (int j = 0; j < config.LayersPerBlock; j++)
                current = _blocks.Residual(current, $"{root}.resnets.{j}");
            if (i < config.BlockOutChannels.Length - 1)
                current = _blocks.Conv(nn.functional.pad(current, new long[] { 0, 1, 0, 1 }), root + ".downsamplers.0.conv", 2, 0);
            hidden.Dispose();
            hidden = current.MoveToOuterDisposeScope();
        }
        var state = _blocks.Bottleneck(hidden, "encoder.mid_block");
        var moments = _blocks.Conv(nn.functional.silu(_blocks.Group(state, "encoder.conv_norm_out")), "encoder.conv_out");
        if (weights.Has("quant_conv.weight")) moments = _blocks.Conv(moments, "quant_conv");
        var pair = moments.chunk(2, 1);
        return (pair[0].MoveToOuterDisposeScope(), pair[1].clamp(-30, 20).MoveToOuterDisposeScope());
    }

    internal Tensor Decode(Tensor latents)
    {
        using var scope = NewDisposeScope();
        var normalized = latents / config.ScalingFactor + (config.ShiftFactor ?? 0);
        if (weights.Has("post_quant_conv.weight")) normalized = _blocks.Conv(normalized, "post_quant_conv");
        var hidden = _blocks.Bottleneck(_blocks.Conv(normalized, "decoder.conv_in"), "decoder.mid_block");
        for (int i = 0; i < config.BlockOutChannels.Length; i++)
        {
            using var block = NewDisposeScope();
            string root = $"decoder.up_blocks.{i}";
            var current = hidden;
            for (int j = 0; j <= config.LayersPerBlock; j++)
                current = _blocks.Residual(current, $"{root}.resnets.{j}");
            if (i < config.BlockOutChannels.Length - 1) current = _blocks.Enlarge(current, root + ".upsamplers.0");
            hidden.Dispose();
            hidden = current.MoveToOuterDisposeScope();
        }
        var rgb = _blocks.Conv(nn.functional.silu(_blocks.Group(hidden, "decoder.conv_norm_out")), "decoder.conv_out");
        if (weights.Has("decoder.time_conv_out.weight")) rgb = _blocks.TimeOutput(rgb, "decoder.time_conv_out");
        return rgb.transpose(0, 1).unsqueeze(0).MoveToOuterDisposeScope();
    }
}
