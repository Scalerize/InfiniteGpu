namespace InfiniteGPU.Compute.Planning;

/// <summary>Two coupled latent streams with time-aligned attention. The video
/// branch alternates gated linear attention and dense attention anchors.</summary>
public sealed record AudioVideoTransformer(int Layers, int Width, int HeadWidth, int AudioWidth, int AudioHeadWidth,
    int AudioChannels, double AudioEpsilon)
{
    public const int Captures = 6;
    public const int ResidualGroup = 8;
    public const int MaximumPrefix = 128;
    public const int MaximumPrompt = 1024;
    public const int TokensPerSecond = 40;

    public bool DenseAttention(int layer)
    {
        int anchors = Math.Max(1, Layers / 4);
        return (long)(layer + 1) * anchors / Layers > (long)layer * anchors / Layers;
    }

    public static int AudioTokens(int frames, int fps)
    {
        if (frames < 1 || fps < 1) throw new InvalidDataException("Invalid audio and video duration.");
        return Math.Max(1, checked((int)(((frames - 1L) * TokensPerSecond + fps - 1L) / fps)));
    }
}

public sealed record AudioVideo(AudioVideoTransformer Transformer, SubpixelVideo Decoder, int KeyValueWidth)
{
    internal DiffusionLayout Layout(DenoisingStack path) =>
        new(Decoder.SpatialScale, Decoder.TemporalScale, Decoder.Patch, 1, 1, Decoder.LatentChannels,
            Decoder.Levels[^1].Channels, 0, checked(path.TextWidth * AudioVideoTransformer.Captures), path.TextHeads,
            path.Channels, path.Expansion, path.Layers) { Denoising = path };

    internal DiffusionWorkspace Workspace(DenoisingStack path, RenderExtent size, long binaryBytes, long latent,
        long tokens, int tile)
    {
        if (size.ImageConditioning || size.Height / Decoder.SpatialScale > 1024 ||
            size.Width / Decoder.SpatialScale > 1024 || (size.Frames - 1) / Decoder.TemporalScale >= 1024)
            throw new ArgumentException("Expected a text prompt and a video within the rotary position table.");
        checked
        {
            const int captures = AudioVideoTransformer.Captures;
            int prompt = Math.Min(size.TextLength, AudioVideoTransformer.MaximumPrompt);
            long length = prompt + AudioVideoTransformer.MaximumPrefix;
            long pair = 2L * length * path.TextWidth;
            long context = 2L * prompt * path.TextWidth * captures;
            var bytes = new long[path.Blocks];
            var boundaries = new long[path.Blocks];
            bytes[0] = binaryBytes + sizeof(float) * 4 * pair;
            long self = 2 * length * length * (path.TextHeads + 2) + 8 * length * path.TextAttention;
            long feed = length * 4 * path.TextExpansion;
            int stride = path.TextLayers / captures;
            for (int i = 0; i <= path.TextLayers; i++)
            {
                long fields = 1 + i / stride;
                if (i != 0) bytes[i] = sizeof(float) * (pair * (4 * fields + 6) + Math.Max(self, feed));
                boundaries[i] = i == path.TextLayers ? sizeof(float) * context + 53L :
                    sizeof(float) * pair * fields + 65L;
            }

            // The common render extent has no frame rate. A rate of one frame
            // per second bounds audio tokens for every permitted worker setting.
            long sound = AudioVideoTransformer.AudioTokens(size.Frames, 1);
            long audio = sound * Transformer.AudioWidth;
            long groups = (Transformer.Layers + AudioVideoTransformer.ResidualGroup - 1L) /
                AudioVideoTransformer.ResidualGroup;
            long visual = tokens * Transformer.Width;
            long attention = Math.Max(tokens, sound) * Math.Max(path.Channels, Transformer.AudioWidth);
            long solver = 16L * (latent + sound * Transformer.AudioChannels);
            long text = 4 * context + length * 8 * (Transformer.Width + Transformer.AudioWidth);
            long predict = (groups + 24) * visual + 32 * audio + 16 * attention +
                4L * Transformer.Width * Transformer.HeadWidth;
            long adapterRows = Math.Min(tile, Math.Max(length, Math.Max(tokens, sound)));
            bytes[path.Denoise] = sizeof(float) * (solver + text + predict + adapterRows * path.AdapterWorkspace);
            boundaries[path.Denoise] = sizeof(float) * latent + 41L;
            bytes[^1] = sizeof(float) * Decoder.DecoderElements(size, tile);
            return new(bytes, sizeof(float) * context, sizeof(float) * latent) { Boundaries = boundaries };
        }
    }
}
