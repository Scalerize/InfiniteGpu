using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private FoldedPatches BindFoldedPatches(string stem, string projector, int textWidth)
    {
        var vision = Component("vision_config");
        var kernel = Shape(stem + "embeddings.patch_embedding.weight", 2);
        if (kernel[1] % 3 != 0 || Has(stem + "embeddings.class_embedding"))
            throw new NotSupportedException(TensorProgram.Incomplete);
        int patch = SquareRoot(kernel[1] / 3);
        int width = (int)kernel[0];
        var positions = Shape(stem + "embeddings.position_embedding.weight", 2);
        if (positions[1] != width) throw new NotSupportedException(TensorProgram.Incomplete);
        int side = SquareRoot(positions[0]);
        vision.Dimension("patch_size", patch);
        vision.Dimension("num_channels", 3);
        vision.Dimension("num_patches", positions[0]);
        vision.TransformerLayers(stem, width, true);
        int heads = vision.Number("num_attention_heads");
        if (heads < 1 || width % heads != 0) throw new NotSupportedException(TensorProgram.Incomplete);
        string layers = stem + "encoder.layers.";
        int depth = Count(layers, Has(layers + "0.self_attn.qkv.weight") ? ".self_attn.qkv.weight" : ".self_attn.q_proj.weight");
        int expansion = checked((int)Shape(layers + "0.mlp.fc1.weight", 2)[0]);
        for (int i = 0; i < depth; ++i)
        {
            Vector(layers + i + ".layer_norm1.weight", width);
            Vector(layers + i + ".layer_norm2.weight", width);
        }
        Vector(stem + "post_layernorm.weight", width);
        var first = Shape(projector + ".linear_1.weight", 2);
        if (first[1] % width != 0) throw new NotSupportedException(TensorProgram.Incomplete);
        int merge = SquareRoot(first[1] / width);
        Matrix(projector + ".linear_2.weight", textWidth, first[0]);
        Dimension("downsample_factor", merge);
        Dimension("encoder_patch_size", patch);
        Dimension("projector_hidden_size", first[0]);
        bool norm = Has(projector + ".layer_norm.weight");
        if (norm) Vector(projector + ".layer_norm.weight", first[1]);
        if (_config.TryGetProperty("projector_use_layernorm", out var normalize) && norm != normalize.GetBoolean())
            throw new NotSupportedException(TensorProgram.Incomplete);
        bool bias = Has(projector + ".linear_1.bias");
        if (_config.TryGetProperty("projector_bias", out var biases) && bias != biases.GetBoolean() ||
            bias != Has(projector + ".linear_2.bias"))
            throw new NotSupportedException(TensorProgram.Incomplete);
        if (bias)
        {
            Vector(projector + ".linear_1.bias", first[0]);
            Vector(projector + ".linear_2.bias", textWidth);
        }

        static double Epsilon(JsonElement config, string key, double fallback)
        {
            double value = config.TryGetProperty(key, out var item) ? item.GetDouble() : fallback;
            return double.IsFinite(value) && value > 0 ? value : throw new NotSupportedException(TensorProgram.Incomplete);
        }

        static string Activation(JsonElement config, string key, string fallback)
        {
            string? name = config.TryGetProperty(key, out var item) ? item.GetString() : fallback;
            return name is "silu" or "gelu" or "gelu_pytorch_tanh" or "gelu_new" or "quick_gelu" or "relu"
                ? name : throw new NotSupportedException(TensorProgram.Unknown);
        }
        var sampling = ImageTiling.Read(_config, checked(patch * merge),
            checked((int)(positions[0] / merge / merge)));
        Apply("vision_config", vision);
        return new(stem, projector, side, patch, merge, depth, width, expansion, heads,
            Epsilon(vision._config, "layer_norm_eps", 1e-6), Activation(vision._config, "hidden_act", "gelu_pytorch_tanh"),
            (int)first[0], textWidth, norm, Epsilon(_config, "projector_layer_norm_eps", 1e-5),
            Activation(_config, "projector_hidden_act", "gelu"), sampling);
    }
}
