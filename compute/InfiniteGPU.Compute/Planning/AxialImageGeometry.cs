using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public AxialImageGeometry? AxialImage { get; init; }
}

/// <summary>Image patches use either a resampled position table or rotary coordinates at
/// patch centers. A feature pyramid stops at its last requested layer.</summary>
public sealed record AxialImageGeometry(string Root, string Stack, int Height, int Width, int PatchHeight, int PatchWidth,
    int Channels, int Expansion, int Heads, int Layers, int Registers, double Theta, ImageFeedForward FeedForward,
    bool Backbone, bool Normalize, bool Reshape, bool ClassTokens, int[] Levels, bool NestedAttention,
    LearnedImageGrid? PositionTable, ImageClassificationHead? Classifier)
{
    public const string Implementation = "dinov3_vit";
    public const string Learned = "dinov2";
    internal static readonly JsonSerializerOptions Options = new()
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, IgnoreReadOnlyProperties = true };

    [JsonIgnore] public bool Rotary => PositionTable == null;
    [JsonIgnore] public string FinalNormName => Root + (Rotary ? "norm" : "layernorm");
    [JsonIgnore] public ImageProjectionNames Projections => new(FeedForward, NestedAttention);
    [JsonIgnore] public bool Gated => Projections.Gated;
    [JsonIgnore] public int Rows => Height / PatchHeight;
    [JsonIgnore] public int Columns => Width / PatchWidth;
    [JsonIgnore] public int Patches => checked(Rows * Columns);
    [JsonIgnore] public int Prefix => checked(Registers + 1);
    [JsonIgnore] public int Tokens => checked(Patches + Prefix);
    [JsonIgnore] public bool FinalNorm => Normalize || Rotary && Levels[^1] == Layers;
    [JsonIgnore] public int Blocks => checked(Levels[^1] + (FinalNorm ? 2 : 1));

    internal static PipelineNetwork Read(JsonElement element) =>
        (element.Deserialize<AxialImageGeometry>(Options) ?? throw new InvalidDataException("Missing image position grid.")).Network();

    internal PipelineNetwork Network()
    {
        Validate();
        return new(PipelineFamily.Vision, Math.Max(0, Blocks - 2),
            Channels, Expansion, Heads, Tokens) { AxialImage = this };
    }

    public void Validate()
    {
        if (Root == null || string.IsNullOrEmpty(Stack) || PatchHeight < 1 || PatchWidth < 1 || Height < PatchHeight ||
            Width < PatchWidth || Channels < 1 || Expansion < 1 || Heads < 1 || Channels % Heads != 0 ||
            Rotary && Channels / Heads % 4 != 0 || Layers < 1 || Registers < 0 || !double.IsFinite(Theta) || Theta < 1 ||
            PositionTable is { Rows: <= 0 } or { Columns: <= 0 } || !Enum.IsDefined(FeedForward) ||
            Classifier is { Classes: <= 0 } || Classifier != null && Backbone || !Backbone && !Normalize ||
            Levels is not { Length: > 0 } || !Backbone && (Levels.Length != 1 || Levels[0] != Layers))
            throw new InvalidDataException("Invalid image patch geometry.");
        int last = -1;
        foreach (int i in Levels)
        {
            if (i <= last || i > Layers) throw new InvalidDataException("Invalid image feature order.");
            last = i;
        }
        if (PositionTable is { } grid) _ = checked(grid.Rows * grid.Columns + 1);
        _ = Tokens;
        _ = Blocks;
    }

    public AxialImageGeometry WithProcessor(JsonElement source)
    {
        string field = source.TryGetProperty("do_center_crop", out var flag) && flag.ValueKind == JsonValueKind.True
            ? "crop_size" : "size";
        return source.TryGetProperty(field, out var input) ? WithSize(input) : this;
    }

    public AxialImageGeometry WithSize(JsonElement input)
    {
        int Dimension(string key, int fallback) => input.ValueKind switch
        {
            JsonValueKind.Number => input.GetInt32(),
            JsonValueKind.Object when input.TryGetProperty(key, out var value) => value.GetInt32(),
            _ => fallback
        };
        var shape = this with { Height = Dimension("height", Dimension("shortest_edge", Height)),
            Width = Dimension("width", Dimension("shortest_edge", Width)) };
        shape.Validate();
        return shape;
    }

    internal int BlockOf(string name)
    {
        if (name.StartsWith(Stack, StringComparison.Ordinal)) return LayerBlock(name, Stack, Layers, Levels[^1]);
        if (Classifier != null && name is ("classifier.weight" or "classifier.bias")) return Blocks - 1;
        if (!name.StartsWith(Root, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var path = name.AsSpan(Root.Length);
        if (path is "embeddings.cls_token" || Registers > 0 && path is "embeddings.register_tokens") return 0;
        if (Rotary)
        {
            if (path is "embeddings.patch_embeddings.weight" or "embeddings.patch_embeddings.bias") return 0;
            if (FinalNorm && path is ("norm.weight" or "norm.bias")) return Blocks - 1;
        }
        else
        {
            if (path is "embeddings.position_embeddings" or "embeddings.patch_embeddings.projection.weight" or
                "embeddings.patch_embeddings.projection.bias") return 0;
            if (FinalNorm && path is ("layernorm.weight" or "layernorm.bias")) return Blocks - 1;
        }
        return PipelineNetwork.Unused;
    }

    internal static int LayerBlock(string name, string stack, int layers, int selected)
    {
        var suffix = name.AsSpan(stack.Length);
        int dot = suffix.IndexOf('.');
        if (dot <= 0 || !int.TryParse(suffix[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            (uint)index >= (uint)layers) throw new InvalidDataException("Invalid image attention layer.");
        return index < selected ? index + 1 : PipelineNetwork.Unused;
    }

    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        // Grid dimensions, current state, and feature levels captured before this block.
        int maps = 1 + Levels.Count(i => i < block);
        return block == Blocks - 1 ? 0 : checked(33 + maps * (20 + (long)Tokens * Channels * sizeof(float)));
    }

    public long[] Workspace(int tile, long binaryBytes, long sourcePixels)
    {
        if (tile < 1 || binaryBytes < 0 || sourcePixels < 0) throw new ArgumentOutOfRangeException();
        checked
        {
            long length = Tokens, rows = Math.Min(tile, length), state = length * Channels;
            long pixels = (long)Width * Height;
            var bytes = new long[Blocks];
            bytes[0] = binaryBytes + 8L * Math.Max(pixels, sourcePixels) + (6 * pixels + 4 * state) * sizeof(float);
            if (PositionTable is { } grid && (grid.Rows != Rows || grid.Columns != Columns))
                bytes[0] += (2 * state + (long)grid.Rows * grid.Columns * Channels) * sizeof(float);
            long frequencies = Rotary ? (long)Patches * (Channels / Heads) : 0;
            var plan = HeadGroupPlan.ForImage(Tokens, Channels, Heads, Expansion, tile);
            long layer = frequencies + (plan.Count == 0
                ? Math.Max(12 * state + 2 * rows * length * Heads, 2 * state + rows * (4L * Channels + 11L * Expansion))
                : plan.LayerElements(Tokens, Channels, Expansion, tile, 11));
            int retained = 0;
            for (int i = 0; i < Levels[^1]; ++i)
            {
                if (Levels[retained] == i) ++retained;
                bytes[i + 1] = (layer + retained * state) * sizeof(float);
            }
            long output = Backbone ? 64 * state * Levels.Length : FeatureMatrixFile.Workspace(state, Channels, 3);
            bytes[^1] = Math.Max(bytes[^1], output + (Classifier?.Classes ?? 0L) * 16);
            return bytes;
        }
    }
}
