namespace InfiniteGPU.Compute.Planning;

/// <summary>Shapes of the three modalities packed into one sequence. The
/// attention width can differ from both the residual and time embeddings.</summary>
public sealed record PackedGeometry(int Channels, int AudioChannels, int Width, int Expansion, int Layers,
    int Refiners, int Heads, int HeadWidth, int Frequency, int TimeHidden, int TimeWidth,
    bool Stacked = false, int CurveRows = 0)
{
    public const int Readout = 50;
    public const int MaximumPrompt = 1024;
    public const int Patch = 2;
    public const int Stereo = 2;
    public const int FrameRate = 24;
    public const double Epsilon = 1e-5;
    public int RotaryPairs => HeadWidth / 8;
    public int Attention => checked(Heads * HeadWidth);
}

/// <summary>Two overlapping windows of five latent frames with three dropped
/// tokens. Each full window yields 17 RGB frames. Only the last window keeps
/// the five predicted overlap frames.</summary>
public sealed record PatchDecoder(int Layers, int Width, int Heads, int Expansion, int Registers)
{
    public bool DirectPixels { get; init; }
    public const int Spatial = 16;
    public const int Temporal = 4;
    public const int Pixels = 3 * Temporal * Spatial * Spatial;
    public const int Clip = 17;
    public const int PerClip = 5;
    public const int Overlap = 2;
    public const int Tail = Overlap * Temporal - (PerClip * Temporal - Clip);

    public static int Clips(int requested)
    {
        if (requested < 1) throw new ArgumentOutOfRangeException(nameof(requested));
        return Math.Max(1, checked((requested - Tail + Clip - 1) / Clip));
    }

    public static int LatentFrames(int requested) => checked(Clips(requested) * PerClip + Overlap);

    public static int AudioRows(int requested)
    {
        long frames = (long)Clips(requested) * Clip + Tail;
        return checked(PackedGeometry.Stereo * (int)Math.Round(frames * 40.0 / PackedGeometry.FrameRate));
    }
}

public sealed record PackedVideo(PackedGeometry Transformer, PatchDecoder Decoder, int KeyValueWidth, int TextDepth)
{
    internal DiffusionLayout Layout(DenoisingStack path) =>
        new(PatchDecoder.Spatial, 1, PatchDecoder.Spatial, PackedGeometry.Patch, PackedGeometry.Patch,
            Transformer.Channels, Decoder.Width, 0, path.TextWidth, path.TextHeads, path.Channels, path.Expansion,
            path.Layers) { Denoising = path };

    internal DiffusionWorkspace Workspace(DenoisingStack path, RenderExtent size, long binaryBytes, long plane, int tile)
    {
        if (size.ImageConditioning) throw new ArgumentException("Expected a text prompt.");
        checked
        {
            long length = Math.Min(size.TextLength, PackedGeometry.MaximumPrompt);
            long context = length * path.TextWidth;
            var bytes = new long[path.Blocks];
            var boundaries = new long[path.Blocks];
            bytes[0] = binaryBytes + sizeof(float) * 4 * context;
            long attention = 2 * length * length * (path.TextHeads + 2) + 8 * length * path.TextAttention;
            long feed = length * 4 * path.TextExpansion;
            for (int i = 0; i <= path.TextLayers; i++)
            {
                if (i != 0) bytes[i] = sizeof(float) * (8 * context + Math.Max(attention, feed));
                boundaries[i] = sizeof(float) * context + 64;
            }

            long frames = PatchDecoder.LatentFrames(size.Frames);
            long sound = PatchDecoder.AudioRows(size.Frames);
            long latent = frames * plane * Transformer.Channels;
            long solver = 16 * (latent + sound * Transformer.AudioChannels);
            long image = frames * plane / PackedGeometry.Patch / PackedGeometry.Patch;
            long packed = length + sound + image;
            long transfer = Decoder.DirectPixels ? image * Transformer.Width : latent;
            long window = Decoder.DirectPixels
                ? plane * frames + (Decoder.Registers + 1) * ((frames + PatchDecoder.PerClip - 1) / PatchDecoder.PerClip)
                : plane * (PatchDecoder.PerClip + PatchDecoder.Overlap) + Decoder.Registers + 1;
            long output = plane * PatchDecoder.Pixels * (4 * frames + 2 * PatchDecoder.PerClip);
            bytes[path.Denoise] = sizeof(float) * (solver + context + 144L * Transformer.Width +
                Math.Min(packed, tile) * path.AdapterWorkspace +
                Residual(packed, Transformer.Width, Transformer.Attention, Transformer.Expansion, tile));
            boundaries[path.Denoise] = sizeof(float) * transfer + 41L;
            bytes[^1] = sizeof(float) * (output + 3 * transfer +
                Residual(window, Decoder.Width, Decoder.Width, Decoder.Expansion, tile));
            return new(bytes, sizeof(float) * context, sizeof(float) * transfer) { Boundaries = boundaries };
        }

        static long Residual(long rows, long width, long attention, long expansion, int tile)
        {
            long batch = Math.Min(rows, tile);
            return checked(rows * (14 * width + 10 * attention + 4 * batch) + 6 * batch * expansion);
        }
    }
}
