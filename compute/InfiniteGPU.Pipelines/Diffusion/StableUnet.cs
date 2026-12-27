using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed class StableUnet(ModelWeights weights, UnetConfig config, int frames, CancellationToken ct,
    int tile = int.MaxValue)
{
    private readonly DiffusionBlocks _blocks = new(weights, config.NormNumGroups, config.NormEps, frames, ct, tile);

    internal Tensor Predict(Tensor sample, double step, Tensor prompt, Tensor? conditions, Tensor? previous = null)
    {
        using var scope = NewDisposeScope();
        long batch = sample.size(0);
        if (sample.size(1) != config.InChannels || batch % frames != 0 || prompt.size(0) != batch)
            throw new InvalidDataException("Invalid UNet conditioning.");
        int levels = config.BlockOutChannels.Length;
        var time = DiffusionBlocks.TimeFeatures(tensor((float)step), config.BlockOutChannels[0],
            config.FreqShift, config.FlipSinToCos);
        var embedding = _blocks.Embed(time, "time_embedding");
        if (conditions is not null)
        {
            var values = DiffusionBlocks.TimeFeatures(conditions, config.AdditionTimeEmbedDim);
            embedding.add_(_blocks.Embed(values.flatten().unsqueeze(0), "add_embedding"));
        }
        embedding = embedding.expand(batch, -1);
        var hidden = _blocks.Conv(config.CenterInputSample ? 2 * sample - 1 : sample, "conv_in");
        if (config.Temporal && (frames > 1 || config.ConditioningLayers == 0))
            hidden = _blocks.TemporalAttention(hidden, previous, "transformer_in", "conditioning_in", 8);
        var skips = new Stack<Tensor>();
        skips.Push(hidden);
        for (int i = 0; i < levels; i++)
        {
            string root = $"down_blocks.{i}";
            for (int j = 0; j < config.Layers(i); j++)
            {
                using var layer = NewDisposeScope();
                var x = Residual(hidden, root, j, embedding);
                hidden = Attend(x, prompt, previous, root, j, i).MoveToOuterDisposeScope();
                skips.Push(hidden);
            }
            if (i < levels - 1)
            {
                var x = config.DownsamplePadding == 0 ? nn.functional.pad(hidden, new long[] { 0, 1, 0, 1 }) : hidden;
                hidden = _blocks.Conv(x, root + ".downsamplers.0.conv", 2, config.DownsamplePadding);
                skips.Push(hidden);
            }
        }

        hidden = Residual(hidden, "mid_block", 0, embedding);
        for (int i = 0; weights.Has($"mid_block.attentions.{i}.proj_in.weight"); i++)
        {
            using var layer = NewDisposeScope();
            var attended = Attend(hidden, prompt, previous, "mid_block", i, levels - 1);
            hidden.Dispose();
            hidden = Residual(attended, "mid_block", i + 1, embedding).MoveToOuterDisposeScope();
        }
        for (int i = 0; i < levels; i++)
        {
            int scale = levels - 1 - i;
            string root = $"up_blocks.{i}";
            for (int j = 0; j <= config.Layers(scale); j++)
            {
                using var layer = NewDisposeScope();
                using var saved = skips.Pop();
                var x = Residual(cat([hidden, saved], 1), root, j, embedding);
                hidden.Dispose();
                hidden = Attend(x, prompt, previous, root, j, scale).MoveToOuterDisposeScope();
            }
            if (scale > 0)
            {
                var next = skips.Peek();
                var up = _blocks.Enlarge(hidden, root + ".upsamplers.0", [next.size(2), next.size(3)]);
                hidden.Dispose();
                hidden = up;
            }
        }
        var result = _blocks.Conv(nn.functional.silu(_blocks.Group(hidden, "conv_norm_out")), "conv_out");
        return result.MoveToOuterDisposeScope();
    }

    private Tensor Residual(Tensor input, string root, int index, Tensor time)
    {
        using var scope = NewDisposeScope();
        var x = _blocks.Residual(input, $"{root}.resnets.{index}", time);
        if (config.Temporal) x = _blocks.TemporalResidual(x, $"{root}.temp_convs.{index}");
        return x.MoveToOuterDisposeScope();
    }

    private Tensor Attend(Tensor x, Tensor prompt, Tensor? previous, string root, int index, int scale)
    {
        string path = $"{root}.attentions.{index}";
        if (!weights.Has(path + ".proj_in.weight")) return x;
        using var scope = NewDisposeScope();
        int heads = config.Heads(scale);
        x = _blocks.Spatial(x, prompt, path, heads);
        if (config.Temporal)
            x = _blocks.TemporalAttention(x, previous, $"{root}.temp_attentions.{index}",
                $"{root}.cond_attentions.{index}", heads);
        return x.MoveToOuterDisposeScope();
    }
}
