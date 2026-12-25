namespace InfiniteGPU.Compute.Planning;

public sealed partial record DiffusionLayout
{
    public DenoisingStack? Denoising { get; init; }

    private DiffusionWorkspace Estimate(DenoisingStack path, RenderExtent size, long binaryBytes,
        long condition, long latent, long tokens, long encode, long decode, int tile, int imagePixels)
    {
        checked
        {
            long length = size.TextLength;
            long pair = 2L * length * path.TextWidth;
            long embedding = pair * 3;
            long source = size.ImageConditioning ? 8L * imagePixels : 0;
            if (size.ImageConditioning && path.Encoder != null)
                encode = pair + 12L * size.Height * size.Width + path.Encoder.Workspace(size, this, tile);
            else if (size.ImageConditioning)
            {
                int height = size.Height / OutputPatch, width = size.Width / OutputPatch;
                int channels = Math.Max(VaeChannels, 3 * OutputPatch * OutputPatch);
                long area = (long)(size.Height / SpatialScale) * (size.Width / SpatialScale);
                int conditioningRows = VolumeSlab.ConditioningTile(height, width, channels, area, tile);
                long scratch = VolumeSlab.Select(1, height, conditioningRows).Scratch(width, channels, 3, 3, 3);
                encode += 12L * width * height * Math.Max(0, channels - VaeChannels);
                encode += Math.Max(scratch, 2 * area * Math.Min(conditioningRows, area));
            }
            var bytes = new long[path.Blocks];
            bytes[0] = binaryBytes + Math.Max(embedding * sizeof(float), encode * sizeof(float) + source);
            // Branches retain their actual token lengths until the final encoder norm. Only
            // one branch runs through a layer at a time, with its independent relative bias.
            long attention = 2L * length * length * (path.TextHeads + 2) + length * path.TextAttention * 7;
            long feed = length * 4 * path.TextExpansion;
            long encoder = condition + 5 * pair + Math.Max(attention, feed);
            Array.Fill(bytes, sizeof(float) * encoder, 1, path.TextLayers);
            long vectors = tokens * Channels;
            long visible = length * Channels;
            long rows = Math.Min(tokens, tile);
            long expanded = rows * path.Expansion;
            // Each query tile has at most twice the head width, so even dense attention
            // fallback occupies at most two complete grids per branch per score tensor.
            long bias = (8L + 4L * Layers) * visible;
            long predict = 2 * Math.Max(16 * vectors, 5 * vectors + 3 * expanded + 4 * rows * Channels);
            long solver = 16L * latent + condition;
            long positions = 4 * tokens * Channels + 20L * Channels + 3L * path.TimeWidth;
            bytes[path.Denoise] = sizeof(float) * (solver + positions + bias + predict);
            var transfers = new long[path.Blocks];
            Array.Fill(transfers, sizeof(float) * condition + (size.ImageConditioning ? 81L : 53L), 0, path.Denoise - 1);
            transfers[path.Denoise - 1] = sizeof(float) * condition + (size.ImageConditioning ? 61L : 33L);
            transfers[path.Denoise] = sizeof(float) * latent + 41L;
            if (path.Decoder != null)
                path.Decoder.Measure(size, this, tile, bytes.AsSpan(path.Denoise + 1), transfers.AsSpan(path.Denoise + 1));
            else bytes[^1] = sizeof(float) * decode;
            return new(bytes, sizeof(float) * condition, sizeof(float) * latent) { Boundaries = transfers };
        }
    }
}
