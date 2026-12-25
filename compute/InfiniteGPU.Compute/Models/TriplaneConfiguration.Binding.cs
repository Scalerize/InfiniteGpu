using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

public sealed partial record TriplaneConfiguration
{
    internal static TriplaneConfiguration Bind(JsonElement root, int expansion, int upscale)
    {
        var config = new Mapping(root);
        var image = config.Component("image_tokenizer", "DINOSingleImageTokenizer");
        var tokenizer = config.Component("tokenizer", "Triplane1DTokenizer");
        var backbone = config.Component("backbone", "Transformer1D");
        var post = config.Component("post_processor", "TriplaneUpsampleNetwork");
        var decoder = config.Component("decoder", "NeRFMLP");
        var renderer = config.Component("renderer", "TriplaneNeRFRenderer");
        var encoder = config.Section("backbone_config");
        if (encoder.Text("hidden_act", "gelu") != "gelu" || encoder.Int("num_channels", 3) != 3 ||
            backbone.Text("activation_fn", "geglu") != "geglu" || backbone.Text("norm_type", "layer_norm") != "layer_norm" ||
            !backbone.Flag("norm_elementwise_affine", true) || backbone.Flag("only_cross_attention") ||
            backbone.Flag("double_self_attention") || renderer.Text("color_activation", "sigmoid") != "sigmoid")
            throw new NotSupportedException(TensorProgram.Unknown);

        var input = new TriplaneImage(image.Text("pretrained_model_name_or_path"), config.Int("cond_image_size"),
            encoder.Int("patch_size"), encoder.Int("image_size"), encoder.Int("num_hidden_layers"),
            encoder.Int("hidden_size"), encoder.Int("intermediate_size"), encoder.Int("num_attention_heads"),
            encoder.Number("layer_norm_eps", 1e-12), encoder.Flag("qkv_bias", true));
        var planes = new PlaneAttention(tokenizer.Int("plane_size"), tokenizer.Int("num_channels"),
            backbone.Int("norm_num_groups", 32), backbone.Int("num_attention_heads"),
            backbone.Int("attention_head_dim"), expansion, backbone.Int("num_layers"), backbone.Flag("attention_bias"),
            post.Int("out_channels"), upscale);
        if (!backbone.MatchesChannels(planes.Width) || backbone.Int("cross_attention_dim") != input.Width ||
            backbone.Int("out_channels", planes.Width) != planes.Width || post.Int("in_channels") != planes.Width)
            throw Invalid();

        var field = new RadianceField(decoder.Int("in_channels"), decoder.Int("n_neurons"),
            decoder.Int("n_hidden_layers"), decoder.Text("activation", "relu"), decoder.Flag("bias", true),
            renderer.Text("feature_reduction", "concat"), (float)renderer.Number("radius"),
            renderer.Text("density_activation", "trunc_exp"), (float)renderer.Number("density_bias", -1),
            renderer.Int("mesh_resolution", 256), (float)renderer.Number("threshold", 25));
        var result = new TriplaneConfiguration(input, planes, field);
        result.Validate();
        return result;
    }

    private static NotSupportedException Invalid() => new(TensorProgram.Incomplete);

    private readonly record struct Mapping(JsonElement Data)
    {
        internal Mapping Section(string key) => Data.TryGetProperty(key, out var item) &&
            item.ValueKind == JsonValueKind.Object ? new(item) : throw Invalid();

        internal Mapping Component(string key, string kind)
        {
            // Validate operation names when provided. No module name is imported or evaluated.
            if (Data.TryGetProperty(key + "_cls", out var item) && (item.ValueKind != JsonValueKind.String ||
                item.GetString()!.Split('.')[^1] != kind)) throw new NotSupportedException(TensorProgram.Unknown);
            return Section(key);
        }

        internal bool MatchesChannels(int width) => Data.TryGetProperty("in_channels", out var value) &&
            (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int channels) && channels == width ||
            value.ValueKind == JsonValueKind.String && value.GetString() == "${tokenizer.num_channels}");

        internal bool Flag(string key, bool fallback = false) => !Data.TryGetProperty(key, out var item) ? fallback :
            item.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw Invalid() };

        internal string Text(string key, string? fallback = null) => !Data.TryGetProperty(key, out var item)
            ? fallback ?? throw Invalid() : item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Invalid();

        internal int Int(string key, int? fallback = null) => !Data.TryGetProperty(key, out var item)
            ? fallback ?? throw Invalid() : item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int value)
                ? value : throw Invalid();

        internal double Number(string key, double? fallback = null) => !Data.TryGetProperty(key, out var item)
            ? fallback ?? throw Invalid() : item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double value)
                ? value : throw Invalid();
    }
}
