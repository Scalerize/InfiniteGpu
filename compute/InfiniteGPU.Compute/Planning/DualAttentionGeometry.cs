using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public DualAttentionGeometry? DualAttention { get; init; }
}

/// <summary>One patch reduction or one residual attention sublayer. Spatial and channel
/// attention have different reduction axes and are safe, independent transfer boundaries.</summary>
public sealed record DualAttentionLayer(string Prefix, int Channels, int Kernel, int Stride, int Padding,
    int Groups, int Expansion, bool Channel, bool Nested, bool PreNorm)
{
    [JsonIgnore] public bool Reduction => Stride != 0;
    [JsonIgnore] public string Projection => Prefix + (Nested ? "proj" : "conv");
    [JsonIgnore] public string Attention => Prefix + (Channel ? "channel_attn" : "window_attn");
    [JsonIgnore] public string AttentionNorm => Nested ? Attention + ".norm" : Prefix + "norm1";
    [JsonIgnore] public string AttentionPath => Attention + (Nested ? ".fn." : ".");
    [JsonIgnore] public string FeedForwardNorm => Prefix + (Nested ? "ffn.norm" : "norm2");
    [JsonIgnore] public string FeedForward => Prefix + (Nested ? "ffn.fn.net." : "ffn.");
    public string Convolution(int index) => Prefix + $"conv{index}" + (Nested ? ".fn.dw" : "");

    public ImageFeatureShape Apply(ImageFeatureShape shape)
    {
        if (!Reduction) return shape;
        int Reduce(int value)
        {
            long span = value + 2L * Padding - Kernel;
            if (span < 0) throw new InvalidDataException("A patch is larger than its input.");
            return checked((int)(span / Stride + 1));
        }
        return new(Reduce(shape.Height), Reduce(shape.Width), Channels);
    }
}

public sealed record DualAttentionText(string Prefix, string OutputPrefix, int Width, int Positions,
    int Vocabulary, int EncoderLayers, int DecoderLayers, int EncoderHeads, int DecoderHeads,
    int EncoderExpansion, int DecoderExpansion, int PositionOffset, bool PreNorm, bool Tied);

public sealed partial record DualAttentionGeometry(DualAttentionLayer[] Layers, int Window, string Activation,
    string Projector, bool LinearProjection, int RowLimit, int ColumnLimit, string[] Sources, DualAttentionText Text,
    int Height = 0, int Width = 0)
{
    public const string Implementation = "dual_attention";
    public const string MissingProcessor = "The model needs preprocessor_config.json with a fixed image size.";
    public const string IncompatibleGrid = "The image processor produces a larger patch grid than the model's learned positions support.";
    public const string IncompatibleTokens = "The image processor token count does not match the model's visual projection.";
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [JsonIgnore] public int Projection => Layers.Length;
    [JsonIgnore] public int Embedding => checked(Projection + 1);
    [JsonIgnore] public int Encoder => checked(Embedding + 1);
    [JsonIgnore] public int Blocks => checked(Encoder + Text.EncoderLayers + 1);
    [JsonIgnore] public string Position => Projector + (LinearProjection ? "image_position_embed." : "image_pos_embed.");
    [JsonIgnore] public int ImageTokens
    {
        get
        {
            int rows = After(Projection - 1).Rows;
            int total = 0;
            foreach (string source in Sources) total = checked(total + (source == "spatial_avg_pool" ? 1 : rows));
            return total;
        }
    }

    internal static PipelineNetwork Read(JsonElement root) =>
        (root.GetProperty(Implementation).Deserialize<DualAttentionGeometry>(Options)
            ?? throw new InvalidDataException("Missing image and text geometry.")).Network();

    internal PipelineNetwork Network()
    {
        Validate();
        return new(PipelineFamily.VisionLanguage, Blocks - 2, Text.Width,
            Math.Max(Text.EncoderExpansion, Text.DecoderExpansion), Math.Max(Text.EncoderHeads, Text.DecoderHeads),
            Text.Positions, VisualLayers: Projection, EncoderLayers: Text.EncoderLayers)
            { DualAttention = this, TiedStart = Embedding };
    }

    public DualAttentionGeometry WithProcessor(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object) throw new NotSupportedException(MissingProcessor);
        bool crop = source.TryGetProperty("do_center_crop", out var center) && center.ValueKind == JsonValueKind.True;
        if (!source.TryGetProperty(crop ? "crop_size" : "size", out var size))
            throw new NotSupportedException(MissingProcessor);
        int Dimension(string side)
        {
            var value = size.ValueKind == JsonValueKind.Object && size.TryGetProperty(side, out var item) ? item : size;
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) && n > 0
                ? n : throw new NotSupportedException(MissingProcessor);
        }
        var model = this with { Height = Dimension("height"), Width = Dimension("width") };
        if (crop && model.Width != model.Height)
            throw new NotSupportedException("The image processor needs a square center crop.");
        model.Validate();
        if (source.TryGetProperty("image_seq_length", out var n) &&
            (n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out int count) || count != model.ImageTokens))
            throw new NotSupportedException(IncompatibleTokens);
        return model;
    }

    private void Validate()
    {
        if (Layers is not { Length: > 0 } || !Layers[0].Reduction || Window < 1 || string.IsNullOrEmpty(Activation) ||
            Projector == null || RowLimit < 1 || ColumnLimit < 1 || Sources is not { Length: > 0 } ||
            Sources.Any(s => s is not ("spatial_avg_pool" or "temporal_avg_pool" or "last_frame")) ||
            Text is not { Width: > 0, Vocabulary: > 0, Positions: > 0, EncoderLayers: > 0, DecoderLayers: > 0,
                EncoderHeads: > 0, DecoderHeads: > 0, EncoderExpansion: > 0, DecoderExpansion: > 0, PositionOffset: >= 0 } ||
            Text.Width % Text.EncoderHeads != 0 || Text.Width % Text.DecoderHeads != 0 ||
            Height < 0 || Width < 0 || (Height == 0) != (Width == 0))
            throw new InvalidDataException("Invalid dual attention configuration.");
        int channels = 3;
        foreach (var layer in Layers)
        {
            if (string.IsNullOrEmpty(layer.Prefix) || layer.Channels < 1 || layer.Kernel < 1 || layer.Padding < 0 ||
                layer.Stride < 0 || !layer.Reduction && (layer.Channels != channels || layer.Groups < 1 ||
                    layer.Channels % layer.Groups != 0 || layer.Expansion < 1 || layer.Kernel % 2 == 0))
                throw new InvalidDataException("Invalid patch or attention dimensions.");
            channels = layer.Channels;
        }
        _ = checked(Window * Window);
        if (Height == 0) return; // Resolved from the pinned image processor at inspection and execution.
        var shape = After(Projection - 1);
        if (shape.Height > RowLimit || shape.Width > ColumnLimit || ImageTokens >= Text.Positions)
            throw new NotSupportedException(IncompatibleGrid);
    }

    public ImageFeatureShape After(int block)
    {
        if ((uint)block >= (uint)Projection) throw new ArgumentOutOfRangeException(nameof(block));
        if (Height < 1 || Width < 1) throw new InvalidDataException(MissingProcessor);
        var shape = new ImageFeatureShape(Height, Width, 3);
        for (int i = 0; i <= block; ++i) shape = Layers[i].Apply(shape);
        return shape;
    }
}
