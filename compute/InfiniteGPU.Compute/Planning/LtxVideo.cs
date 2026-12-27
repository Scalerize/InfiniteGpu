using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>One denoising step updates video and audio together. In a state-conditioned
/// renderer the second input is a feature grid with its own patch projection instead.</summary>
public sealed record LtxGeometry(int Layers, int Width, int Heads, int Latents, int AudioWidth, int AudioHeads,
    int AudioChannels, int Connectors, int AudioConnectors, int Registers, int WorldChannels = 0)
{
    public const int MaximumPrompt = 1024;
    public bool VideoFeedBias { get; init; } = true;
    public bool AudioFeedBias { get; init; } = true;
    public bool KeyframeEmbedding { get; init; }
    public bool PromptTiming { get; init; } = true;
    public int SequenceLength(int prompt)
    {
        if (prompt < 1 || Registers < 1 || MaximumPrompt % Registers != 0)
            throw new InvalidDataException("A video prompt needs complete groups of text registers.");
        return ((Math.Min(MaximumPrompt, prompt) - 1) / Registers + 1) * Registers;
    }

    public static int AudioTokens(int frames, int rate)
    {
        // 16 kHz, hop size 160, four spectrogram frames per latent.
        if (frames < 1 || rate < 1) throw new InvalidDataException("Invalid audio and video duration.");
        return Math.Max(1, checked((int)Math.Round(25.0 * frames / rate)));
    }
}

public sealed record LtxVideo(PromptTower Language, LtxGeometry Transformer, SubpixelVideo Decoder)
{
    internal DiffusionLayout Layout(DenoisingStack path) =>
        new(Decoder.SpatialScale, Decoder.TemporalScale, Decoder.Patch, 1, 1, Decoder.LatentChannels,
            Decoder.Levels[^1].Channels, 0, path.TextWidth, path.TextHeads, path.Channels, path.Expansion, path.Layers)
            { Denoising = path };

    internal int Block(string name, DenoisingStack path)
    {
        if (name == path.Embedding) return 0;
        if (name == DenoisingStack.Text + "norm.weight") return Language.NumHiddenLayers;
        if (name is "vae.latents_mean" or "vae.latents_std") return path.Blocks - 1;
        if (Transformer.WorldChannels != 0 && name.StartsWith("connectors.audio_", StringComparison.Ordinal))
            return PipelineNetwork.Unused;
        if (name.StartsWith("connectors.", StringComparison.Ordinal)) return path.TextLayers;
        if (name.StartsWith(DenoisingStack.Text + "layers.", StringComparison.Ordinal))
        {
            int index = PipelineNetwork.Layer(name, DenoisingStack.Text + "layers.") ?? -1;
            if ((uint)index >= (uint)Language.NumHiddenLayers)
                throw new InvalidDataException("Unexpected causal text layer.");
            return index + 1;
        }
        return PipelineNetwork.Unused;
    }

    internal DiffusionWorkspace Workspace(DenoisingStack path, RenderExtent size, long binaryBytes, long latent,
        long tokens, int tile)
    {
        if (size.ImageConditioning) throw new ArgumentException("Expected a text prompt.");
        checked
        {
            var model = Transformer;
            long length = model.SequenceLength(size.TextLength);
            long pair = 2L * length * path.TextWidth;
            long captures = pair * (Language.NumHiddenLayers + 1);
            long context = 2L * length * (model.Width + model.AudioWidth);
            var peak = new long[path.Blocks];
            var boundaries = new long[path.Blocks];
            long self = length * length * (path.TextHeads + 2L) + length * 12 * path.TextAttention;
            long feed = length * 6 * path.TextExpansion;
            for (int i = 0; i <= Language.NumHiddenLayers; ++i)
            {
                long fields = 2L * length * Language.Fields(i);
                long input = i == 0 ? 0 : 2L * length * Language.Fields(i - 1);
                peak[i] = sizeof(float) * (4 * Math.Max(input, fields) + Math.Max(self, feed)) + (i == 0 ? binaryBytes : 0);
                // Two branch tensors. Each keeps only non-padding rows.
                boundaries[i] = sizeof(float) * fields + 128;
            }
            peak[path.TextLayers] = sizeof(float) * (5 * captures + 24 * context + 4 * length * length);
            boundaries[path.TextLayers] = sizeof(float) * context + 128;
            // Rate 1 bounds the audio state even when FPS is selected after planning.
            long sound = model.WorldChannels > 0 ? 0 : LtxGeometry.AudioTokens(size.Frames, 1);
            long visual = tokens * (model.WorldChannels > 0 ? 2 : 1);
            long solver = 20 * (latent + sound * model.AudioChannels + tokens * model.WorldChannels);
            long features = visual * model.Width + sound * model.AudioWidth;
            long adapterRows = Math.Min(tile, 2 * Math.Max(visual, Math.Max(sound, length)));
            peak[path.Denoise] = sizeof(float) * (solver + 8 * context + 48 * features + adapterRows * path.AdapterWorkspace +
                4L * Math.Max(visual, Math.Max(sound, length)) * Math.Min(tile, Math.Max(visual, sound)));
            boundaries[path.Denoise] = sizeof(float) * latent + 41L;
            peak[^1] = sizeof(float) * Decoder.DecoderElements(size, tile);
            return new(peak, sizeof(float) * context, sizeof(float) * latent) { Boundaries = boundaries };
        }
    }
}
