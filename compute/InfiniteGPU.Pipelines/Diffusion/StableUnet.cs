using System.Text.Json;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed record UnetConfig
{
    public required int[] BlockOutChannels { get; init; }
    public int InChannels { get; init; }
    public int OutChannels { get; init; }
    public int AdditionTimeEmbedDim { get; init; }
    public int NormNumGroups { get; init; } = 32;
    public double NormEps { get; init; } = 1e-5;
    public JsonElement AttentionHeadDim { get; init; }
    public JsonElement CrossAttentionDim { get; init; }
    public int PromptWidth => At(CrossAttentionDim, 0, 0);
    public JsonElement NumAttentionHeads { get; init; }
    public JsonElement LayersPerBlock { get; init; }
    public bool FlipSinToCos { get; init; } = true;
    public bool CenterInputSample { get; init; }
    public int FreqShift { get; init; }
    public int DownsamplePadding { get; init; } = 1;
    private static int At(JsonElement item, int index, int fallback) => item.ValueKind switch
    {
        JsonValueKind.Array => item[index].GetInt32(),
        JsonValueKind.Number => item.GetInt32(),
        _ => fallback
    };
    public int Layers(int index) => At(LayersPerBlock, index, 2);
    public int Heads(int index) => At(NumAttentionHeads, index, At(AttentionHeadDim, index, 8));
}

internal sealed class StableUnet(ModelWeights weights, UnetConfig config, int frames, CancellationToken ct)
{
    private readonly DiffusionBlocks _blocks = new(weights, config.NormNumGroups, config.NormEps, frames, ct);

    internal Tensor Predict(Tensor sample, double step, Tensor prompt, Tensor? conditions)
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
        var skips = new Stack<Tensor>();
        skips.Push(hidden);
        for (int i = 0; i < levels; i++)
        {
            string root = $"down_blocks.{i}";
            for (int j = 0; j < config.Layers(i); j++)
            {
                using var layer = NewDisposeScope();
                var x = _blocks.Residual(hidden, $"{root}.resnets.{j}", embedding);
                hidden = _blocks.Spatial(x, prompt, $"{root}.attentions.{j}", config.Heads(i)).MoveToOuterDisposeScope();
                skips.Push(hidden);
            }
            if (i < levels - 1)
            {
                var x = config.DownsamplePadding == 0 ? nn.functional.pad(hidden, new long[] { 0, 1, 0, 1 }) : hidden;
                hidden = _blocks.Conv(x, root + ".downsamplers.0.conv", 2, config.DownsamplePadding);
                skips.Push(hidden);
            }
        }

        hidden = _blocks.Residual(hidden, "mid_block.resnets.0", embedding);
        for (int i = 0; weights.Has($"mid_block.attentions.{i}.proj_in.weight"); i++)
        {
            using var layer = NewDisposeScope();
            var attended = _blocks.Spatial(hidden, prompt, $"mid_block.attentions.{i}", config.Heads(levels - 1));
            hidden.Dispose();
            hidden = _blocks.Residual(attended, $"mid_block.resnets.{i + 1}", embedding).MoveToOuterDisposeScope();
        }
        for (int i = 0; i < levels; i++)
        {
            int scale = levels - 1 - i;
            string root = $"up_blocks.{i}";
            for (int j = 0; j <= config.Layers(scale); j++)
            {
                using var layer = NewDisposeScope();
                using var saved = skips.Pop();
                var x = _blocks.Residual(cat([hidden, saved], 1), $"{root}.resnets.{j}", embedding);
                hidden.Dispose();
                hidden = _blocks.Spatial(x, prompt, $"{root}.attentions.{j}", config.Heads(scale)).MoveToOuterDisposeScope();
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
}
