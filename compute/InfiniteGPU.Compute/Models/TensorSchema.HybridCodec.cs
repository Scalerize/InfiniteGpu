using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private HybridCodeGeometry BindHybridCodes(JsonElement config, string prefix = "model.")
    {
        var shape = HybridCodeGeometry.Read(config);
        string root = prefix + "depth_decoder.";
        if (Count(root + "depth_embeddings.", ".embedding.weight") != shape.Codebooks)
            throw new NotSupportedException(TensorProgram.Incomplete);
        foreach (var parameter in WeightLayout.HybridCodeParameters(shape, prefix))
        {
            if (parameter.Dimensions is [var width]) Vector(parameter.Name, width);
            else Matrix(parameter.Name, parameter.Dimensions[0], parameter.Dimensions[1]);
        }
        return shape with { Depth = BindHybridShape(shape.Depth, root + "model.") };
    }

    private HybridCodecGeometry BindHybridCodec(JsonElement config, string prefix = "audio_tokenizer.")
    {
        if (config.TryGetProperty("model", out var nested)) config = nested;
        string root = prefix + "decoder.lfm.";
        var decoder = config.TryGetProperty("decoder_lfm_config", out var description) &&
            description.ValueKind == JsonValueKind.Object
            ? BindHybrid(description, root, config.GetProperty("decoder_window").GetInt32())
            : BindHybridShape(CodecBackbone(config, root), root);
        var shape = HybridCodecGeometry.Read(config, decoder);
        int width = shape.QuantizerWidth, features = checked(shape.Radices().Length * shape.Codebooks);
        if (width != features) Linear("quantizer.project_out", width, features);
        else if (Has(prefix + "quantizer.project_out.weight") || Has(prefix + "quantizer.project_out.bias"))
            throw new NotSupportedException(TensorProgram.Incomplete);
        Linear("from_quantizer", decoder.Width, width);
        Linear("decoder.lin", 2L * shape.Bins, decoder.Width);
        if (Has(prefix + "decoder.istft.window")) Vector(prefix + "decoder.istft.window", shape.Fourier);
        return shape;

        void Linear(string name, long output, long input)
        {
            Matrix(prefix + name + ".weight", output, input);
            Vector(prefix + name + ".bias", output);
        }
    }

    // Some codec descriptions omit the nested backbone. Its operator order and sizes are in the tensor header.
    private HybridGeometry CodecBackbone(JsonElement config, string root)
    {
        int layers = Count(root + "layers.", ".operator_norm.weight");
        int width = (int)Shape(root + "embedding_norm.weight", 1)[0];
        int expansion = (int)Shape(root + "layers.0.feed_forward.w1.weight", 2)[0];
        int window = config.GetProperty("decoder_window").GetInt32();
        var ops = new char[layers];
        int heads = 1, kv = 1, size = width, kernel = 0;
        bool bias = false;
        for (int i = 0; i < layers; ++i)
        {
            string layer = root + $"layers.{i}.";
            bool conv = Has(layer + "conv.conv.weight");
            if (conv == Has(layer + "self_attn.q_proj.weight"))
                throw new NotSupportedException(TensorProgram.Incomplete);
            ops[i] = conv ? 'c' : 's';
            if (conv)
            {
                kernel = (int)Shape(layer + "conv.conv.weight", 3)[2];
                bias = Has(layer + "conv.conv.bias");
            }
            else
            {
                string key = layer + "self_attn.";
                size = (int)Shape(key + (Has(key + "gate_proj.weight") ? "q_norm.weight" : "q_layernorm.weight"), 1)[0];
                heads = (int)Shape(key + "q_proj.weight", 2)[0] / size;
                kv = (int)Shape(key + "k_proj.weight", 2)[0] / size;
            }
        }
        int positions = config.TryGetProperty("max_position_embeddings", out var context) ? context.GetInt32() : int.MaxValue;
        double epsilon = config.TryGetProperty("norm_eps", out var eps) ? eps.GetDouble() : 1e-5;
        double theta = config.TryGetProperty("rope_theta", out var rope) ? rope.GetDouble() : 1_000_000;
        if (heads < 1 || kv < 1 || heads % kv != 0 || size % 2 != 0 || window < 1 || positions < 1 ||
            !double.IsFinite(epsilon) || epsilon <= 0 || !double.IsFinite(theta) || theta < 1)
            throw new NotSupportedException(TensorProgram.Incomplete);
        return new(width, expansion, heads, kv, size, positions, new(ops), kernel, window, epsilon, theta, theta,
            1, 1, false, Has(root + "layers.0.post_operator_norm.weight"), bias, false, 1);
    }
}
