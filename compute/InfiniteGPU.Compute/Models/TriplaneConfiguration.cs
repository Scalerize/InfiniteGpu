using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed record TriplaneImage(string Repository, int Size, int Patch, int PretrainingSize, int Layers, int Width,
    int Expansion, int Heads, double Epsilon, bool Bias)
{
    [JsonIgnore] public int Tokens => checked((Size / Patch) * (Size / Patch) + 1);
}

public sealed record PlaneAttention(int Side, int Width, int Groups, int Heads, int HeadWidth, int Expansion,
    int Layers, bool Bias, int Channels, int Upscale)
{
    [JsonIgnore] public int Tokens => checked(3 * Side * Side);
    [JsonIgnore] public int Inner => checked(Heads * HeadWidth);
    [JsonIgnore] public int OutputSide => checked(Side * Upscale);
}

public sealed record RadianceField(int Features, int Hidden, int Layers, string Activation, bool Bias,
    string Reduction, float Radius, string Density, float Offset, int Resolution, float Threshold);

/// <summary>Image-conditioned learned planes followed by a continuous density and colour field.
/// Shapes and layer counts are bound once, before a lease contains a slice of the model.</summary>
public sealed partial record TriplaneConfiguration(TriplaneImage Image, PlaneAttention Planes, RadianceField Field)
{
    public const string Implementation = "triplane_field";
    public const string Encoder = "image_tokenizer.model.";
    public const string VisionLayers = Encoder + "encoder.layer.";
    public const string Stack = "backbone.transformer_blocks.";
    public const string Queries = "tokenizer.embeddings";
    public const string Upsampler = "post_processor.upsample";
    public const string Decoder = "decoder.layers.";

    [JsonIgnore] public string ImageRepository => Image.Repository;
    [JsonIgnore] public int ImageSize => Image.Size;
    [JsonIgnore] public int Projection => checked(Image.Layers + 1);
    [JsonIgnore] public int Upsample => checked(Projection + Planes.Layers + 1);
    [JsonIgnore] public int Blocks => checked(Upsample + 2);

    internal static PipelineNetwork Read(JsonElement root)
    {
        var model = root.GetProperty(Implementation).Deserialize<TriplaneConfiguration>(SpatialGeneration.Options)
            ?? throw new InvalidDataException(TensorProgram.Incomplete);
        model.Validate();
        var planes = model.Planes;
        return new(PipelineFamily.Spatial, model.Blocks - 2, planes.Inner, planes.Expansion, planes.Heads,
            Math.Max(model.Image.Tokens, planes.Tokens), VisualLayers: model.Image.Layers) { Triplane = model };
    }

    public void Validate()
    {
        if (Image == null || Planes == null || Field == null || !HubRevision.ValidName(Image.Repository) ||
            Image.Size < 1 || Image.Patch < 1 || Image.Size % Image.Patch != 0 ||
            Image.PretrainingSize < 1 || Image.PretrainingSize % Image.Patch != 0 ||
            Image.Layers < 1 || Image.Width < 1 || Image.Heads < 1 || Image.Width % Image.Heads != 0 ||
            Image.Expansion < 1 || !(Image.Epsilon > 0) || !double.IsFinite(Image.Epsilon) ||
            Planes.Side < 1 || Planes.Width < 1 || Planes.Groups < 1 || Planes.Width % Planes.Groups != 0 ||
            Planes.Heads < 1 || Planes.HeadWidth < 1 || Planes.Expansion < 1 || Planes.Layers < 1 ||
            Planes.Channels < 1 || Planes.Upscale < 1 || Field.Hidden < 1 || Field.Layers < 1 ||
            Field.Activation is not ("silu" or "relu") || Field.Reduction is not ("concat" or "mean") ||
            Field.Features != (Field.Reduction == "concat" ? 3L : 1L) * Planes.Channels ||
            Field.Density is not ("exp" or "trunc_exp" or "relu" or "softplus") ||
            !(Field.Radius > 0) || !float.IsFinite(Field.Radius) || !float.IsFinite(Field.Offset) ||
            !(Field.Threshold > 0) || !float.IsFinite(Field.Threshold))
            throw new InvalidDataException(TensorProgram.Incomplete);
        _ = Blocks;
        _ = Image.Tokens;
        _ = Planes.Tokens;
        _ = Planes.Inner;
        _ = Planes.OutputSide;
        _ = MeshSide(0);
    }

    internal int BlockOf(string name)
    {
        if (name.StartsWith(Encoder + "embeddings.", StringComparison.Ordinal)) return 0;
        if (name.StartsWith(VisionLayers, StringComparison.Ordinal)) return Layer(VisionLayers, Image.Layers) + 1;
        if (name.StartsWith(Encoder + "layernorm.", StringComparison.Ordinal)) return Image.Layers;
        if (name == Queries || name.StartsWith("backbone.norm.", StringComparison.Ordinal) ||
            name.StartsWith("backbone.proj_in.", StringComparison.Ordinal)) return Projection;
        if (name.StartsWith(Stack, StringComparison.Ordinal)) return Projection + 1 + Layer(Stack, Planes.Layers);
        if (name.StartsWith("backbone.proj_out.", StringComparison.Ordinal) ||
            name.StartsWith(Upsampler + ".", StringComparison.Ordinal)) return Upsample;
        if (name.StartsWith(Decoder, StringComparison.Ordinal)) return Blocks - 1;
        return PipelineNetwork.Unused;

        int Layer(string root, int count)
        {
            var rest = name.AsSpan(root.Length);
            int dot = rest.IndexOf('.');
            if (dot <= 0 || !int.TryParse(rest[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                (uint)index >= (uint)count) throw new InvalidDataException(TensorProgram.Incomplete);
            return index;
        }
    }
}
