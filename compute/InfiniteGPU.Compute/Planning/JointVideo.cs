namespace InfiniteGPU.Compute.Planning;

/// <summary>Joint text and video attention with a spatially conditioned causal decoder.
/// Widths are listed from latent space to RGB, in execution order.</summary>
public sealed record JointVideo(int LatentChannels, int Patch, int HeadWidth, int[] Widths, int Residuals)
{
    public const int TemporalScale = 4;
    public const int ChunkFrames = 2;

    internal DiffusionLayout Layout(DenoisingStack path) =>
        new(1 << (Widths.Length - 1), TemporalScale, 1, Patch, Patch, LatentChannels,
            Widths[^1], 0, path.TextWidth, path.TextHeads, path.Channels, path.Expansion, path.Layers)
            { Denoising = path };

    internal long DecoderElements(RenderExtent size, long latent)
    {
        checked
        {
            long pixels = (long)size.Height * size.Width;
            int frames = (size.Frames - 1) / TemporalScale + 1;
            // Each temporal convolution retains its last two input planes. Subsequent
            // chunks see those planes but normalize only their own frames.
            long peak = 0, cache = 0;
            long plane = pixels >> (2 * (Widths.Length - 1));
            int window = Math.Min(frames, ChunkFrames + frames % ChunkFrames);
            int input = Widths[0];
            cache += 2 * plane * (LatentChannels + 4L * input);
            for (int level = 0; level < Widths.Length; ++level)
            {
                int output = Widths[level];
                cache += 2 * plane * (input + (2L * Residuals - 1) * output);
                long volume = plane * window * Math.Max(input, Math.Max(output, LatentChannels));
                peak = Math.Max(peak, 12 * volume + 4 * plane * Math.Max(input, output));
                if (level == Widths.Length - 1) break;
                input = output;
                plane *= 4;
                if (level < 2) window = checked(2 * window - window % 2);
            }
            cache += 2 * plane * Widths[^1];
            return 2 * latent + peak + cache + 9 * pixels * (size.Frames + TemporalScale - 1);
        }
    }
}
