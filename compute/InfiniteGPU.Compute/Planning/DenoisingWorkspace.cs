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
            if (path.Streams is { } streams)
            {
                if (size.ImageConditioning)
                    throw new ArgumentException("This latent stream schedule accepts text conditioning only.");
                if (streams.Paired) tokens *= 2;
                else
                {
                    long frames = (size.Frames - 1) / TemporalScale + 1L;
                    long active = streams.BlockFrames + (frames > streams.BlockFrames ? streams.HistoryFrames : 0);
                    tokens = tokens / frames * active;
                }
            }
            if (path.DualStream is { } dual)
            {
                if (size.ImageConditioning)
                    throw new ArgumentException("This dual-stream denoiser accepts text conditioning only.");
                length = dual.Glyph
                    ? Math.Min(DualStreamVideo.GlyphPrompt, length) + DualStreamVideo.GlyphPrefix
                    : Math.Min(DualStreamVideo.MaximumPrompt, length) + DualStreamVideo.TemplateLength;
                condition = dual.Glyph ? 2L * (length * path.TextWidth + (long)dual.PoolLength * dual.PoolWidth)
                    : length * path.TextWidth + dual.PoolWidth;
                encode = 16L * dual.PoolLength * dual.PoolWidth + 4L * dual.PoolLength * dual.PoolExpansion +
                    2L * dual.PoolHeads * dual.PoolLength * dual.PoolLength + condition;
                decode += (long)size.Height * size.Width * size.Frames * VaeChannels * 8;
            }
            if (path.Parallel != null)
            {
                length = Math.Min(ParallelVideo.MaximumPrompt, length) + ParallelVideo.MaximumPrefix;
                condition = length * path.TextWidth + (size.ImageConditioning ? latent / ((size.Frames - 1) / TemporalScale + 1L) : 0L);
            }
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
            if (path.Parallel is { } joint)
            {
                var tower = joint.Language.Shape;
                long recurrent = joint.Language.Delta!.Workspace(tower, length);
                Array.Fill(bytes, Math.Max(sizeof(float) * encoder, recurrent + sizeof(float) * condition), 1, path.TextLayers);
                tokens += length;
            }
            if (path.DualStream is { Glyph: true } glyph) length += glyph.PoolLength;
            long vectors = tokens * Channels;
            long visible = length * Channels;
            if (path.Joint != null || path.DualStream != null)
            {
                if (size.ImageConditioning)
                    throw new ArgumentException("This joint denoiser accepts text conditioning only.");
                // Text participates in all queries, keys and values alongside the image patches.
                tokens += length;
                vectors += visible;
                if (path.Joint != null) decode = path.Joint.DecoderElements(size, latent);
            }
            long rows = Math.Min(tokens, tile);
            long expanded = rows * path.Expansion;
            // Each query tile has at most twice the head width, so even dense attention
            // fallback occupies at most two complete grids per branch per score tensor.
            long bias = (8L + 4L * Layers) * visible;
            long predict = 2 * Math.Max(16 * vectors, 5 * vectors + 3 * expanded + 4 * rows * Channels);
            long solver = 16L * latent + condition;
            if (path.Parallel is { } parallel)
            {
                predict += parallel.RoutingElements(size, this);
                predict += 3L * rows * Math.Max(parallel.ContextExpansion, parallel.RefinementWidth * 2L);
                solver += 2L * LatentChannels * PatchHeight * PatchWidth * Channels;
            }
            if (path.Streams is { Causal: true } windows)
                solver += 12L * windows.BlockFrames * (size.Width / SpatialScale) * (size.Height / SpatialScale) * LatentChannels;
            long positions = 4 * tokens * Channels + 20L * Channels + 3L * path.TimeWidth;
            long adapterRows = Math.Min(tile, 2 * Math.Max(tokens, length));
            bytes[path.Denoise] = sizeof(float) * (solver + positions + bias + predict + adapterRows * path.AdapterWorkspace);
            var transfers = new long[path.Blocks];
            Array.Fill(transfers, sizeof(float) * condition + (size.ImageConditioning ? 81L : 53L), 0, path.Denoise - 1);
            transfers[path.Denoise - 1] = sizeof(float) * condition +
                (path.DualStream != null ? 49L : size.ImageConditioning ? 61L : 33L);
            if (path.DualStream is { Glyph: true })
                Array.Fill(transfers, sizeof(float) * condition + 128L, 0, path.Denoise);
            if (path.Parallel != null)
                Array.Fill(transfers, sizeof(float) * condition + (size.ImageConditioning ? 73L : 45L), 0, path.Denoise - 1);
            if (path.LastDenoise > path.Denoise)
            {
                // Both phases run the same prediction geometry with disjoint weights.
                // UniPC needs up to four volumes, the prompt and optional source frame,
                // plus one small solver descriptor and the IGPA tensor headers.
                bytes[path.LastDenoise] = bytes[path.Denoise] + 4 * sizeof(float) * latent;
                transfers[path.Denoise] = sizeof(float) * (condition + 4 * latent) + 256L;
            }
            transfers[path.LastDenoise] = sizeof(float) * latent + 41L;
            if (path.Decoder != null)
                path.Decoder.Measure(size, this, tile, bytes.AsSpan(path.LastDenoise + 1), transfers.AsSpan(path.LastDenoise + 1));
            else bytes[^1] = sizeof(float) * decode;
            return new(bytes, sizeof(float) * condition, sizeof(float) * latent) { Boundaries = transfers };
        }
    }
}
