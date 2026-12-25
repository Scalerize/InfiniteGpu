using System.Globalization;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record DualAttentionGeometry
{
    internal int BlockOf(string name)
    {
        for (int i = 0; i < Layers.Length; i++)
            if (name.StartsWith(Layers[i].Prefix, StringComparison.Ordinal)) return i;
        if (name.StartsWith(Position, StringComparison.Ordinal) ||
            name.StartsWith(Projector + "image_proj_norm.", StringComparison.Ordinal) ||
            name == Projector + "visual_temporal_embed.pos_idx_to_embed" ||
            name == Projector + (LinearProjection ? "image_projection.weight" : "image_projection"))
            return Projection;
        if (name == Text.OutputPrefix + "final_logits_bias" || name == Text.OutputPrefix + "lm_head.weight")
            return Blocks - 1;
        if (!name.StartsWith(Text.Prefix, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var path = name.AsSpan(Text.Prefix.Length);
        if (path is "shared.weight") return Text.Tied ? PipelineNetwork.BothEnds : Embedding;
        if (path.StartsWith("decoder.", StringComparison.Ordinal)) return Blocks - 1;
        if (!path.StartsWith("encoder.", StringComparison.Ordinal)) return PipelineNetwork.Unused;
        if (path.StartsWith("encoder.layer_norm.", StringComparison.Ordinal)) return Blocks - 2;
        const string prefix = "encoder.layers.";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return Embedding;
        path = path[prefix.Length..];
        int dot = path.IndexOf('.');
        if (dot <= 0 || !int.TryParse(path[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int layer) ||
            (uint)layer >= (uint)Text.EncoderLayers)
            throw new InvalidDataException("Invalid language encoder depth.");
        return checked(Encoder + layer);
    }

    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        if (block == Blocks - 1) return 0;
        // The text prefix length is request-dependent. Charge the largest allowed by the model.
        return block < Projection ? checked(37L + sizeof(float) * After(block).Elements) :
            checked(33L + sizeof(float) * (long)(block == Projection ? ImageTokens : Text.Positions) * Text.Width);
    }

    public long[] Workspace(long binaryBytes, int imagePixels, int tile, int maxNewTokens)
    {
        if (binaryBytes < 0 || imagePixels < 0 || tile < 1 || maxNewTokens < 0)
            throw new ArgumentOutOfRangeException();
        checked
        {
            var bytes = new long[Blocks];
            var shape = new ImageFeatureShape(Height, Width, 3);
            long input = shape.Rows;
            for (int i = 0; i < Layers.Length; ++i)
            {
                var layer = Layers[i];
                long previous = shape.Elements;
                shape = layer.Apply(shape);
                long count = shape.Elements, rows = Math.Min(tile, shape.Rows);
                if (layer.Reduction)
                {
                    bytes[i] = (3L * previous + 3L * count) * sizeof(float);
                    continue;
                }
                // Independent window batches or two row passes over the global channel reduction.
                long attention;
                if (layer.Channel)
                {
                    long groupMatrix = (long)layer.Channels * (layer.Channels / layer.Groups);
                    attention = 3L * groupMatrix + 8L * layer.Channels * rows;
                }
                else
                {
                    long window = (long)Window * Window;
                    long windows = ((shape.Height + Window - 1L) / Window) * ((shape.Width + Window - 1L) / Window);
                    long batch = Math.Min(windows, Math.Max(1L, tile / window));
                    long queryRows = Math.Min(window, tile);
                    attention = 8L * batch * window * layer.Channels +
                        2L * batch * queryRows * window * layer.Groups;
                }
                long ffn = rows * (3L * layer.Expansion + 3L * layer.Channels);
                long convolution = (long)layer.Kernel * layer.Kernel * shape.Rows;
                bytes[i] = (4L * count + Math.Max(convolution, Math.Max(attention, ffn))) * sizeof(float);
            }
            bytes[0] += binaryBytes + 8L * Math.Max(input, imagePixels);
            bytes[Projection] = (3L * shape.Elements + ImageTokens * (2L * shape.Channels + 3L * Text.Width)) * sizeof(float);
            long n = Text.Positions, state = n * Text.Width;
            bytes[Embedding] = (6L * state + 2L * n) * sizeof(float);
            long encoder = (16L * state + 2L * n * n * Text.EncoderHeads +
                3L * n * Text.EncoderExpansion) * sizeof(float);
            Array.Fill(bytes, encoder, Encoder, Text.EncoderLayers);
            // Cross-attention keys and values are static. Only the causal cache grows with generation.
            long target = Math.Min(n, maxNewTokens + 2L);
            long cache = 2L * Text.DecoderLayers * (n + target) * Text.Width;
            bytes[^1] = (cache + 5L * state + 2L * Text.DecoderHeads * n + 4L * Text.Vocabulary +
                3L * Text.DecoderExpansion + 32L * Text.Width) * sizeof(float);
            return bytes;
        }
    }
}
