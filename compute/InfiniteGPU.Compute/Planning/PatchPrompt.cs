using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Square patch groups folded into a token sequence by one learned projection.
/// The final encoder block can exchange these rows with a separate decoder group.</summary>
public sealed record PatchPrompt(string Vision, string Projection, int Layers, int Side, int Ratio,
    int Channels, int Width, int Positions, int Token, bool ChannelsLast, int ImageSize)
{
    public int Boundary => checked(Layers + 2);
    public int Rows => checked(Side / Ratio * (Side / Ratio));
    public int SourceRows => checked(Side * Side);

    internal void Validate()
    {
        if (string.IsNullOrEmpty(Vision) || !Vision.EndsWith('.') || string.IsNullOrEmpty(Projection) ||
            Layers < 1 || Layers >= int.MaxValue - 2 || Side < 1 || Ratio < 1 || Side % Ratio != 0 ||
            Channels < 1 || Width < 1 || Positions < Rows || Token < 0 || ImageSize < 1 || ImageSize % Side != 0 ||
            (long)SourceRows * Channels > int.MaxValue || (long)Rows * Width > int.MaxValue)
            throw new InvalidDataException(TensorProgram.Incomplete);
    }

    internal int BlockOf(string name)
    {
        if (name.StartsWith(Vision + "embeddings.", StringComparison.Ordinal)) return 0;
        if (PipelineNetwork.Layer(name, Vision + "encoder.layers.") is { } visual)
            return visual < Layers ? visual + 1 : throw new InvalidDataException(TensorProgram.Incomplete);
        if (name.StartsWith(Vision + "post_layernorm.", StringComparison.Ordinal) ||
            name.StartsWith(Projection + ".", StringComparison.Ordinal)) return Boundary - 1;
        return Boundary;
    }

    public static string DefaultText(int frames) => frames > 1 ? "Describe this video." : "Describe this image.";
    public const string Start = "<|im_start|>User:";
    public const string Before = "<fake_token_around_image><global-img>";
    public const string After = "<fake_token_around_image>";
    public const string End = "<end_of_utterance>\nAssistant:";

    public int PromptTokens(int frames, int maximumBytes)
    {
        if (frames < 1 || maximumBytes < 0 || (long)frames * Rows > Positions)
            throw new InvalidDataException("Too many patches for the decoder context.");
        long markers = Start.Length + End.Length + (long)frames * (Before.Length + After.Length);
        return (int)Math.Min(Positions, checked((long)frames * Rows + markers + Math.Max(DefaultText(frames).Length, maximumBytes)));
    }

    public long[] Workspace(PipelineNetwork model, int frames, int tile, long binaryBytes, int imagePixels)
    {
        if (frames < 1 || tile < 1 || binaryBytes < 0 || imagePixels < 0 || (long)frames * Rows > Positions)
            throw new InvalidDataException("Invalid patch prompt dimensions.");
        checked
        {
            long length = SourceRows, pixels = (long)ImageSize * ImageSize;
            long rows = Math.Min(tile, length), state = length * Channels;
            long features = (long)Rows * Width;
            var bytes = new long[Boundary + 1];
            // VideoInput visits one source frame at a time, even when several samples refer to it.
            bytes[0] = binaryBytes + 8L * Math.Max(pixels, imagePixels) + (6 * pixels + 4 * state) * sizeof(float);
            long attention = 2L * rows * length * model.Heads;
            long feedForward = rows * (4L * model.Expansion + 3L * Channels);
            long layer = (10 * state + Math.Max(attention, feedForward)) * sizeof(float);
            Array.Fill(bytes, layer, 1, Layers);
            bytes[Boundary - 1] = (4 * state + features) * sizeof(float);
            // The final stage holds all projected rows, plus one frame during the copy.
            bytes[Boundary] = ((long)frames + 1) * features * sizeof(float);
            return bytes;
        }
    }

    public long TransferBytes(int block, int frames)
    {
        if (block < 0 || block >= Boundary || frames < 1) throw new ArgumentOutOfRangeException(nameof(block));
        bool projected = block == Boundary - 1;
        long values = projected ? (long)Rows * Width : (long)SourceRows * Channels;
        // Signature and boundary, then the frame count, dtype, rank, dimensions and FP32 values.
        return checked(9L + frames * ((projected ? 5L : 6L) * sizeof(int) + values * sizeof(float)));
    }
}
