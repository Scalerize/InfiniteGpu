using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Temporal patches, learned grid positions and axial rotation followed by a spatial
/// merger. The projected rows are a media prefix for an autoregressive decoder.</summary>
public sealed record GridPrompt(string Vision, string Text, string Head, int Layers, int Width, int Expansion,
    int Heads, int Side, int PatchSize, int TemporalPatchSize, int Merge, int Channels, bool ChannelsLast,
    double Theta, double Epsilon, string Activation, int TextWidth, int Positions,
    int ImageToken, int? VideoToken, int StartToken, int EndToken) : IVisionPatches
{
    public const string Implementation = "rotary_grid";
    public HybridVisionSampling Image { get; init; } = new();
    public HybridVisionSampling Video { get; init; } = new();

    [JsonIgnore] public int Boundary => checked(Layers + 2);
    [JsonIgnore] public int Factor => checked(PatchSize * Merge);
    [JsonIgnore] public int PatchWidth => checked(Channels * TemporalPatchSize * PatchSize * PatchSize);
    [JsonIgnore] public int MergedWidth => checked(Width * Merge * Merge);

    internal static GridPrompt Read(JsonElement root) => root.GetProperty("grid_prompt")
        .Deserialize<GridPrompt>(HybridModel.Options) ?? throw new InvalidDataException(TensorProgram.Missing);

    internal GridPrompt WithProcessor(JsonElement source, string file) => file switch
    {
        "processor_config.json" => this with
        {
            Image = source.TryGetProperty("image_processor", out var image) ? HybridVisionSampling.Read(image, this) : Image,
            Video = source.TryGetProperty("video_processor", out var video) ? HybridVisionSampling.Read(video, this) : Video
        },
        "preprocessor_config.json" => this with { Image = HybridVisionSampling.Read(source, this) },
        "video_preprocessor_config.json" => this with { Video = HybridVisionSampling.Read(source, this) },
        _ => this
    };

    internal PipelineNetwork Network()
    {
        if (Vision == null || Vision.Any(char.IsControl) || string.IsNullOrEmpty(Text) || string.IsNullOrEmpty(Head) ||
            Layers < 1 || Width < 4 || Expansion < 1 || Heads < 1 || Width % Heads != 0 || Width / Heads % 4 != 0 ||
            Side < 1 || PatchSize < 1 || TemporalPatchSize < 1 || Merge < 1 || Channels != 3 ||
            !double.IsFinite(Theta) || Theta < 1 || !double.IsFinite(Epsilon) || Epsilon <= 0 ||
            Activation is not ("gelu" or "gelu_new" or "gelu_pytorch_tanh" or "silu" or "relu") ||
            TextWidth < 1 || Positions < 1 || ImageToken < 0 || VideoToken < 0 || VideoToken == ImageToken ||
            StartToken < 0 || EndToken < 0 || StartToken == EndToken || StartToken == ImageToken ||
            StartToken == VideoToken || EndToken == ImageToken || EndToken == VideoToken)
            throw new InvalidDataException(TensorProgram.Incomplete);
        _ = checked(Factor * Factor + PatchWidth + MergedWidth);
        return new(PipelineFamily.VisionLanguage, Layers, Width, Expansion, Heads, Positions, VisualLayers: Layers)
            { GridPrompt = this };
    }

    internal int BlockOf(string name)
    {
        if (name.StartsWith(Text, StringComparison.Ordinal) || name == Head) return Boundary;
        if (!name.StartsWith(Vision, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var suffix = name.AsSpan(Vision.Length);
        if (suffix is "pos_embed.weight" or "patch_embed.proj.weight" or "patch_embed.proj.bias") return 0;
        if (suffix.StartsWith("merger.", StringComparison.Ordinal)) return Boundary - 1;
        if (PipelineNetwork.Layer(name, Vision + "blocks.") is int index)
            return (uint)index < Layers ? index + 1 : throw new InvalidDataException(TensorProgram.Incomplete);
        return PipelineNetwork.Unused;
    }

    public long TransferBytes(int block, HybridVisionBounds bounds)
    {
        if ((uint)block >= (uint)Boundary) throw new ArgumentOutOfRangeException(nameof(block));
        bool projected = block == Boundary - 1;
        return this.TransferBytes(bounds, projected ? TextWidth : Width, projected);
    }

    public long MediaTokens(HybridVisionBounds bounds, bool video)
    {
        // Two delimiter IDs per group, plus a timestamp for video. Each ASCII byte may form its own token.
        long markers = video ? "<214748364.7 seconds>".Length + 2 : 2;
        return checked(bounds.TotalRows / Merge / Merge + markers * bounds.Groups);
    }

    public long[] Workspace(HybridVisionBounds bounds, int sourcePixels, int tile, long binaryBytes)
    {
        if (bounds.GroupRows < 1 || sourcePixels < 1 || tile < 1 || binaryBytes < 0)
            throw new InvalidDataException("Invalid grid workspace.");
        checked
        {
            long rows = bounds.GroupRows, chunk = Math.Min(tile, rows), state = rows * Width;
            long patches = Math.Max(chunk, (long)Merge * Merge);
            long pixels = rows * PatchSize * PatchSize;
            var bytes = new long[Boundary + 1];
            bytes[0] = binaryBytes + 7L * sourcePixels + sizeof(float) * (state +
                pixels * (Channels * (long)TemporalPatchSize + 6) + patches * (PatchWidth + 4L * Width));
            long attention = 10 * state + 2L * Math.Min(chunk, 2 * Width / Heads) * rows * Heads;
            long expansion = 4 * state + chunk * (3L * Expansion + 2L * Width);
            Array.Fill(bytes, sizeof(float) * Math.Max(attention, expansion), 1, Layers);
            long projected = rows / Merge / Merge;
            bytes[Boundary - 1] = sizeof(float) * (state + projected * TextWidth +
                Math.Min(projected, chunk) * (5L * MergedWidth + TextWidth));
            long input = bounds.TotalRows / Merge / Merge;
            bytes[Boundary] = 4L * sizeof(float) * input * TextWidth + 64L * bounds.Groups;
            return bytes;
        }
    }
}
