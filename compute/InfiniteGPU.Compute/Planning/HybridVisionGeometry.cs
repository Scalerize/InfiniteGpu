using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

/// <summary>A hybrid visual tower operates independently on temporal groups. Neighbouring
/// spatial patches are merged only when projecting their features into the language model.</summary>
public sealed partial record HybridVisionGeometry(HybridGeometry Encoder, int PatchSize, int TemporalPatchSize, int Channels,
    int ProjectorHiddenSize, int TextWidth, double LayerNormEpsilon, string Activation, bool Bias) : IVisionPatches
{
    public HybridVisionSampling Image { get; init; } = new();
    public HybridVisionSampling Video { get; init; } = new();
    [JsonIgnore] public int Blocks => checked(Encoder.Layers + 2);
    [JsonIgnore] public int Merge => Encoder.SpatialMerge;
    [JsonIgnore] public int Factor => checked(PatchSize * Merge);
    [JsonIgnore] public int PatchWidth => checked(Channels * TemporalPatchSize * PatchSize * PatchSize);
    [JsonIgnore] public int MergedWidth => checked(Encoder.Width * Merge * Merge);

    public static HybridVisionGeometry Read(JsonElement root)
    {
        var vision = root.GetProperty("vision_config");
        var encoder = HybridGeometry.Read(vision);
        int patch = vision.GetProperty("patch_size").GetInt32();
        int temporal = vision.GetProperty("temporal_patch_size").GetInt32();
        int channels = vision.GetProperty("in_channels").GetInt32();
        int expansion = root.GetProperty("projector_hidden_size").GetInt32();
        int output = root.GetProperty("text_config").GetProperty("hidden_size").GetInt32();
        double epsilon = root.GetProperty("projector_layer_norm_eps").GetDouble();
        string? activation = root.GetProperty("projector_hidden_act").GetString();
        bool bias = root.GetProperty("projector_bias").GetBoolean();
        if (!encoder.Axial || root.GetProperty("downsample_factor").GetInt32() != encoder.SpatialMerge ||
            patch <= 0 || temporal <= 0 || channels != 3 || expansion <= 0 || output <= 0 ||
            !double.IsFinite(epsilon) || epsilon <= 0 || activation is not ("gelu" or "gelu_new" or "gelu_fast" or
                "gelu_pytorch_tanh" or "gelu_python" or "quick_gelu" or "relu" or "relu2" or "silu" or
                "swish" or "tanh" or "sigmoid" or "mish" or "linear" or "identity"))
            throw new NotSupportedException("Unsupported hybrid visual projection.");
        var shape = new HybridVisionGeometry(encoder, patch, temporal, channels, expansion, output, epsilon, activation, bias);
        _ = shape.PatchWidth;
        _ = shape.MergedWidth;
        _ = checked(shape.Factor * shape.Factor);
        return shape;
    }

    public HybridVisionGeometry WithProcessor(JsonElement source) => this with
    {
        Image = source.TryGetProperty("image_processor", out var image) ? HybridVisionSampling.Read(image, this) : Image,
        Video = source.TryGetProperty("video_processor", out var video) ? HybridVisionSampling.Read(video, this) : Video
    };

    public int BlockOf(string name, string prefix = "model.")
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var suffix = name.AsSpan(prefix.Length);
        if (suffix is "vision_tower.patchifier.weight" or "vision_tower.embedding_norm.weight") return 0;
        if (suffix.StartsWith("multi_modal_projector.", StringComparison.Ordinal)) return Blocks - 1;
        const string stack = "vision_tower.layers.";
        if (!suffix.StartsWith(stack, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var layer = suffix[stack.Length..];
        int dot = layer.IndexOf('.');
        if (dot <= 0 || !int.TryParse(layer[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            (uint)index >= (uint)Encoder.Layers) throw new InvalidDataException("Invalid hybrid visual layer.");
        return 1 + index;
    }
}
