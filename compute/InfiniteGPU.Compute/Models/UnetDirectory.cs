namespace InfiniteGPU.Compute.Models;

/// <summary>Check the entire residual and attention stack from metadata. The
/// shape of each skip comes from the producer, including asymmetric levels.</summary>
internal sealed class UnetDirectory(UnetConfig config, IReadOnlyCollection<WeightSlice> tensors)
{
    private readonly Dictionary<string, long[]> _weights = tensors
        .Where(w => w.Name.StartsWith("unet.", StringComparison.Ordinal))
        .ToDictionary(w => w.Name[5..], w => w.Dimensions, StringComparer.Ordinal);

    internal void Validate(int latent, int prompt)
    {
        if (config.BlockOutChannels is not { Length: > 0 and <= 12 } widths ||
            config.DownBlockTypes?.Length != widths.Length || config.UpBlockTypes?.Length != widths.Length ||
            config.InChannels != latent || config.OutChannels != latent || config.PromptWidth != prompt ||
            config.CrossAttentionDim.ValueKind != System.Text.Json.JsonValueKind.Number ||
            config.ActFn is not ("silu" or "swish") || config.NormNumGroups <= 0 ||
            config.DownsamplePadding is not (0 or 1) || config.NormEps is <= 0 or > 1 ||
            config.MidBlockScaleFactor != 1 || config.TimeCondProjDim != null ||
            config.ConditioningLayers is < 0 or > 64 || config.NumAttentionHeads.ValueKind is not
                (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined) ||
            widths.Any(c => c is <= 0 or > 65536 || c % config.NormNumGroups != 0))
            throw new NotSupportedException("Unsupported U-Net channel, normalization or time settings.");
        for (int i = 0; i < widths.Length; i++)
            if (config.Layers(i) is < 1 or > 64 || config.DownBlockTypes[i] is not ("CrossAttnDownBlock3D" or "DownBlock3D") ||
                config.UpBlockTypes[i] is not ("CrossAttnUpBlock3D" or "UpBlock3D"))
                throw new NotSupportedException("Unsupported U-Net depth or block class.");

        int current = widths[0];
        Pair("conv_in", current, latent, 3, 3);
        Pair("time_embedding.linear_1", current * 4, current);
        Pair("time_embedding.linear_2", current * 4, current * 4);
        int inner = config.TemporalProjectionWidth;
        Attention("transformer_in", current, inner, inner);
        History("conditioning_in", current, inner, latent);
        var skips = new Stack<int>();
        skips.Push(current);
        for (int i = 0; i < widths.Length; i++)
        {
            string root = $"down_blocks.{i}";
            for (int layer = 0; layer < config.Layers(i); layer++)
            {
                Residual(root, layer, current, widths[i]);
                current = widths[i];
                if (config.DownBlockTypes[i] == "CrossAttnDownBlock3D") Attend(root, layer, current, i);
                skips.Push(current);
            }
            if (i + 1 == widths.Length) continue;
            Pair(root + ".downsamplers.0.conv", current, current, 3, 3);
            skips.Push(current);
        }
        Residual("mid_block", 0, current, current);
        Attend("mid_block", 0, current, widths.Length - 1);
        Residual("mid_block", 1, current, current);
        for (int i = 0; i < widths.Length; i++)
        {
            int scale = widths.Length - i - 1;
            string root = $"up_blocks.{i}";
            for (int layer = 0; layer <= config.Layers(scale); layer++)
            {
                Residual(root, layer, current + skips.Pop(), widths[scale]);
                current = widths[scale];
                if (config.UpBlockTypes[i] == "CrossAttnUpBlock3D") Attend(root, layer, current, scale);
            }
            if (scale > 0) Pair(root + ".upsamplers.0.conv", current, current, 3, 3);
        }
        Pair("conv_norm_out", current);
        Pair("conv_out", latent, current, 3, 3);
        if (_weights.Count != 0)
            throw new NotSupportedException("The U-Net has parameters outside its declared blocks.");
    }

    private void Residual(string root, int index, int input, int output)
    {
        var path = $"{root}.resnets.{index}.";
        Pair(path + "norm1", input);
        Pair(path + "conv1", output, input, 3, 3);
        Pair(path + "time_emb_proj", output, 4L * config.BlockOutChannels[0]);
        Pair(path + "norm2", output);
        Pair(path + "conv2", output, output, 3, 3);
        if (input != output) Pair(path + "conv_shortcut", output, input, 1, 1);
        for (int n = 1; n <= 4; n++)
        {
            var name = $"{root}.temp_convs.{index}.conv{n}.";
            Pair(name + "0", output);
            Pair(name + (n == 1 ? "2" : "3"), output, output, 3, 1, 1);
        }
    }

    private void Attend(string root, int index, int dim, int scale)
    {
        _ = config.Heads(scale);
        Attention($"{root}.attentions.{index}", dim, dim, config.PromptWidth);
        Attention($"{root}.temp_attentions.{index}", dim, dim, dim);
        History($"{root}.cond_attentions.{index}", dim, dim, config.InChannels);
    }

    private void Attention(string root, int input, int inner, int cross)
    {
        Pair(root + ".norm", input);
        Pair(root + ".proj_in", inner, input);
        Transformer(root + ".transformer_blocks.0", inner, inner, cross);
        Pair(root + ".proj_out", input, inner);
    }

    private void History(string root, int channels, int projection, int latent)
    {
        if (config.ConditioningLayers == 0) return;
        if (!_weights.TryGetValue(root + ".hidden_proj_in.weight", out var shape) ||
            shape is not [> 0 and <= 65536, _]) throw new InvalidDataException("Missing history projection.");
        long width = shape[0];
        Pair(root + ".encoder_conv_in", width, latent, 1, 1, 1);
        Pair(root + ".hidden_ln", channels);
        Pair(root + ".hidden_proj_in", width, channels);
        Pair(root + ".hidden_proj_out", channels, width);
        for (int layer = 0; layer < config.ConditioningLayers; layer++)
            Transformer($"{root}.transformer_blocks.{layer}", width, projection, width);
    }

    private void Transformer(string path, long width, long projection, long context)
    {
        for (int n = 1; n <= 2; n++)
        {
            Pair($"{path}.norm{n}", width);
            var head = $"{path}.attn{n}.";
            Match(head + "to_q.weight", projection, width);
            Match(head + "to_k.weight", projection, n == 1 ? width : context);
            Match(head + "to_v.weight", projection, n == 1 ? width : context);
            Pair(head + "to_out.0", width, projection);
        }
        Pair(path + ".norm3", width);
        Pair(path + ".ff.net.0.proj", 8 * width, width);
        Pair(path + ".ff.net.2", width, 4 * width);
    }

    private void Pair(string path, params long[] dimensions)
    {
        Match(path + ".weight", dimensions);
        Match(path + ".bias", dimensions[0]);
    }

    private void Match(string name, params long[] expected)
    {
        if (!_weights.Remove(name, out var actual) || !actual.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException($"Inconsistent U-Net parameter {name}.");
    }
}
