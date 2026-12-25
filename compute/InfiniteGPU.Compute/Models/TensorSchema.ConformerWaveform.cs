using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram ConformerWaveform(string prefix)
    {
        if (AudioFlag("add_adapter") || AudioFlag("use_intermediate_ffn_before_adapter"))
            throw new NotSupportedException(TensorProgram.Unknown);
        string root = prefix + "encoder.layers.";
        int layers = Count(root, ".self_attn.linear_q.weight");
        int width = (int)Shape(root + "0.self_attn.linear_q.weight", 2)[0];
        int expansion = (int)Shape(root + "0.ffn1.intermediate_dense.weight", 2)[0];
        Dimension("num_hidden_layers", layers);
        Dimension("hidden_size", width);
        Dimension("intermediate_size", expansion);
        Attention("num_attention_heads", width);
        int heads = Number("num_attention_heads");

        bool convolution = Has(prefix + "feature_extractor.conv_layers.0.conv.weight");
        int channels = 0;
        if (convolution) WaveformFrontEnd(prefix, width, convolutionalPositions: false);
        else
        {
            channels = (int)Shape(prefix + "feature_projection.projection.weight", 2)[1];
            Dimension("feature_projection_input_dim", channels);
            SequenceNorm(prefix + "feature_projection.layer_norm", channels);
            SequenceProjection(prefix + "feature_projection.projection", width, channels);
        }
        bool stable = Has(prefix + "encoder.layer_norm.weight");
        if (stable) SequenceNorm(prefix + "encoder.layer_norm", width);
        int kernel = (int)Shape(root + "0.conv_module.depthwise_conv.weight", 3)[2];
        Dimension("conv_depthwise_kernel_size", kernel);
        bool causal = Has(root + "0.conv_module.depthwise_layer_norm.weight");
        if (!causal && kernel % 2 == 0) throw new NotSupportedException(TensorProgram.Incomplete);
        var geometry = ConformerPosition(root + "0.self_attn.", width, heads, channels, kernel, causal);
        for (int i = 0; i < layers; i++)
        {
            string layer = $"{root}{i}.";
            foreach (string branch in new[] { "ffn1", "ffn2" })
            {
                SequenceNorm(layer + branch + "_layer_norm", width);
                SequenceProjection(layer + branch + ".intermediate_dense", expansion, width);
                SequenceProjection(layer + branch + ".output_dense", width, expansion);
            }
            SequenceNorm(layer + "self_attn_layer_norm", width);
            SequenceNorm(layer + "final_layer_norm", width);
            string attention = layer + "self_attn.";
            foreach (string projection in new[] { "linear_q", "linear_k", "linear_v", "linear_out" })
                SequenceProjection(attention + projection, width, width);
            if (geometry.Position == "relative")
            {
                Matrix(attention + "linear_pos.weight", width, width);
                Matrix(attention + "pos_bias_u", heads, width / heads);
                Matrix(attention + "pos_bias_v", heads, width / heads);
            }
            if (geometry.Position == "relative_key")
                Matrix(attention + "distance_embedding.weight", (long)geometry.Left + geometry.Right + 1, width / heads);
            string module = layer + "conv_module.";
            SequenceNorm(module + "layer_norm", width);
            Conv(module + "pointwise_conv1", checked(2 * width), width, 1);
            Conv(module + "pointwise_conv2", width, width, 1);
            Conv(module + "depthwise_conv", width, 1, kernel);
            if (causal) SequenceNorm(module + "depthwise_layer_norm", width);
            else
            {
                SequenceNorm(module + "batch_norm", width);
                Vector(module + "batch_norm.running_mean", width);
                Vector(module + "batch_norm.running_var", width);
            }
        }
        return WaveformHeads(prefix, width, layers, stable, conformer: geometry);

        void Conv(string name, int rows, int columns, int size)
        {
            if (!Shape(name + ".weight", 3).AsSpan().SequenceEqual([(long)rows, columns, size]))
                throw new NotSupportedException(TensorProgram.Incomplete);
            if (Has(name + ".bias")) Vector(name + ".bias", rows);
        }
    }

    private WaveformConformer ConformerPosition(string path, int width, int heads, int channels, int kernel, bool causal)
    {
        bool relative = Has(path + "linear_pos.weight");
        bool learned = Has(path + "distance_embedding.weight");
        string position = relative ? "relative" : learned ? "relative_key" : "none";
        if (_config.TryGetProperty("position_embeddings_type", out var item))
            position = item.ValueKind is JsonValueKind.Null or JsonValueKind.String
                ? item.GetString() ?? "none" : throw new NotSupportedException(TensorProgram.Incomplete);
        if (position is not ("none" or "relative" or "relative_key" or "rotary"))
            throw new NotSupportedException(TensorProgram.Unknown);
        double theta = 10000;
        if (position == "rotary" && _config.TryGetProperty("rotary_embedding_base", out var value))
            theta = value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0;
        int left = learned ? Number("left_max_position_embeddings", 64) : 0;
        int right = learned ? Number("right_max_position_embeddings", 8) : 0;
        if ((position == "relative") != relative || (position == "relative_key") != learned ||
            relative && width % 2 != 0 || left < 0 || right < 0 || !double.IsFinite(theta) || theta <= 0 ||
            position == "rotary" && width / heads % 2 != 0)
            throw new NotSupportedException(TensorProgram.Incomplete);
        return new(channels, kernel, causal, position, left, right, theta);
    }
}
