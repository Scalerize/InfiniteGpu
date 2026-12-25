namespace InfiniteGPU.Compute.Planning;

public sealed partial record VideoDecoder
{
    internal void Measure(RenderExtent size, DiffusionLayout layout, int tile, Span<long> peak, Span<long> transfers)
    {
        if (peak.Length != Blocks || transfers.Length != Blocks || tile < 1)
            throw new ArgumentException("Incompatible video decoder budget.");
        checked
        {
            int height = size.Height / layout.SpatialScale, width = size.Width / layout.SpatialScale;
            int frames = 1 + (size.Frames - 1) / layout.TemporalScale;
            long plane = (long)height * width;
            long volume = frames * plane;
            long attention = 2L * Math.Min(tile, plane) * volume;
            long scratch = VolumeSlab.Select(frames, height, tile).Scratch(width, Math.Max(Latent, Width), 3, 3, 3);
            // Entry: latent rescale, post-quantization, causal projection and per-frame self-attention.
            peak[0] = sizeof(float) * (volume * (4L * Latent + 11L * Width) + Math.Max(scratch, attention));
            transfers[0] = 41L + sizeof(float) * volume * Width;
            for (int i = 0; i < Levels.Length; i++)
            {
                var stage = Levels[i];
                long input = volume * stage.Input;
                long features = volume * stage.Channels;
                var slab = VolumeSlab.Select(frames, height, tile);
                scratch = slab.Scratch(width, Math.Max(stage.Input, stage.Channels), 3, 3, 3);
                long active = input + 4 * features + scratch;
                if (stage.Temporal)
                {
                    long causal = slab.Scratch(width, stage.Channels, 3, 1, 1);
                    active = Math.Max(active, input + 7 * features + causal);
                    frames = (frames - 1) * 2 + 1;
                }
                if (stage.Spatial)
                {
                    long temporal = frames * plane * stage.Channels;
                    var batch = VolumeSlab.Select(frames, height, Math.Max(1, tile / 2));
                    long expanded = (batch.Rows + 2L) * batch.Frames * width * 4;
                    long filter = expanded * (11L * stage.Channels + stage.Output);
                    height *= 2;
                    width *= 2;
                    plane *= 4;
                    long output = frames * plane * stage.Output;
                    // The residual adds through strided views. No materialized channel
                    // repetitions or second permuted output survive the expansion filter.
                    active = Math.Max(active, input + temporal + output + filter);
                }
                volume = frames * plane;
                peak[i + 1] = sizeof(float) * active;
                transfers[i + 1] = 41L + sizeof(float) * volume * stage.Output;
            }
            if (frames != size.Frames || height * Patch != size.Height || width * Patch != size.Width)
                throw new InvalidDataException("Mismatched spatial or temporal expansion.");
            // The final convolution unpacks each channel patch into RGB. Codec runtime is a
            // separate, server-configured reserve charged only to the last worker.
            long pixels = (long)size.Height * size.Width;
            int channels = Levels[^1].Output;
            scratch = VolumeSlab.Select(frames, height, tile).Scratch(width, channels, 3, 3, 3);
            peak[^1] = sizeof(float) * (volume * channels + 3L * pixels * frames +
                Math.Max(scratch, 3L * pixels * frames + 16 * pixels));
        }
    }
}
