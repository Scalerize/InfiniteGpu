using System.Numerics;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram Conformer()
    {
        var encoder = Component("encoder_config");
        long width = Shape("encoder.subsampling.linear.weight", 2)[0];
        encoder.Dimension("hidden_size", width);
        encoder.Attention("num_attention_heads", width);
        int heads = encoder.Number("num_attention_heads");
        if ((width & 1) != 0 || encoder.Number("num_key_value_heads", heads) != heads)
            throw new NotSupportedException(TensorProgram.Unknown);
        int factor = encoder.Number("subsampling_factor", 8);
        int stride = encoder.Number("subsampling_conv_stride", 2);
        if (factor < 2 || !BitOperations.IsPow2(factor) || stride < 1)
            throw new NotSupportedException(TensorProgram.Incomplete);
        long[] stem = Shape("encoder.subsampling.layers.0.weight", 4);
        long channels = stem[0];
        if (stem[1] != 1 || stem[2] != stem[3] || stem[2] % 2 == 0)
            throw new NotSupportedException(TensorProgram.Incomplete);
        encoder.Dimension("subsampling_conv_channels", channels);
        encoder.Dimension("subsampling_conv_kernel_size", stem[2]);
        int bins = encoder.Number("num_mel_bins");
        if (bins < 1) throw new NotSupportedException(TensorProgram.Incomplete);
        int frequencies = (bins - 1) / stride + 1;
        for (int i = 1; i < BitOperations.Log2((uint)factor); ++i)
        {
            Kernel($"encoder.subsampling.layers.{3 * i - 1}.weight", channels, 1, (int)stem[2], (int)stem[2]);
            Kernel($"encoder.subsampling.layers.{3 * i}.weight", channels, channels, 1, 1);
            frequencies = (frequencies - 1) / stride + 1;
        }
        Matrix("encoder.subsampling.linear.weight", width, checked(frequencies * channels));
        int layers = Count("encoder.layers.", ".self_attn.q_proj.weight");
        encoder.Dimension("num_hidden_layers", layers);
        long expanded = Shape("encoder.layers.0.feed_forward1.linear1.weight", 2)[0];
        int kernel = (int)Shape("encoder.layers.0.conv.depthwise_conv.weight", 3)[2];
        if (kernel % 2 == 0) throw new NotSupportedException(TensorProgram.Incomplete);
        encoder.Dimension("conv_kernel_size", kernel);
        encoder.Dimension("intermediate_size", expanded);
        for (int i = 0; i < layers; ++i)
        {
            string p = $"encoder.layers.{i}.";
            foreach (string key in new[] { "q_proj", "k_proj", "v_proj", "o_proj", "relative_k_proj" })
                Matrix(p + "self_attn." + key + ".weight", width, width);
            Matrix(p + "self_attn.bias_u", heads, width / heads);
            Matrix(p + "self_attn.bias_v", heads, width / heads);
            foreach (string key in new[] { "norm_feed_forward1", "norm_feed_forward2", "norm_conv", "norm_self_att", "norm_out" })
                Vector(p + key + ".weight", width);
            for (int j = 1; j <= 2; ++j)
            {
                Matrix(p + $"feed_forward{j}.linear1.weight", expanded, width);
                Matrix(p + $"feed_forward{j}.linear2.weight", width, expanded);
            }
            if (!Shape(p + "conv.depthwise_conv.weight", 3).AsSpan().SequenceEqual([width, 1, kernel]) ||
                !Shape(p + "conv.pointwise_conv1.weight", 3).AsSpan().SequenceEqual([2 * width, width, 1]) ||
                !Shape(p + "conv.pointwise_conv2.weight", 3).AsSpan().SequenceEqual([width, width, 1]))
                throw new NotSupportedException(TensorProgram.Incomplete);
            foreach (string key in new[] { "weight", "bias", "running_mean", "running_var" }) Vector(p + "conv.norm." + key, width);
        }
        Apply("encoder_config", encoder);
        if (Has("ctc_head.weight"))
        {
            long[] output = Shape("ctc_head.weight", 3);
            if (output[1] != width || output[2] != 1) throw new NotSupportedException(TensorProgram.Incomplete);
            Dimension("vocab_size", output[0]);
            Default("blank_token_id", Number("pad_token_id", (int)output[0] - 1));
            return Model("parakeet_ctc", "automatic-speech-recognition", "audio-feature-extraction");
        }
        if (!Has("joint.head.weight")) return Model("parakeet_encoder", "audio-feature-extraction");

        long[] embedding = Shape("decoder.embedding.weight", 2);
        long vocab = embedding[0], units = embedding[1];
        Dimension("decoder_hidden_size", units);
        Dimension("vocab_size", vocab);
        if ((uint)Number("blank_token_id", -1) >= vocab) throw new NotSupportedException(TensorProgram.Incomplete);
        int layersLstm = Count("decoder.lstm.weight_ih_l", "");
        Dimension("num_decoder_layers", layersLstm);
        for (int i = 0; i < layersLstm; ++i)
        {
            Matrix($"decoder.lstm.weight_ih_l{i}", 4 * units, units);
            Matrix($"decoder.lstm.weight_hh_l{i}", 4 * units, units);
            Vector($"decoder.lstm.bias_ih_l{i}", 4 * units);
            Vector($"decoder.lstm.bias_hh_l{i}", 4 * units);
        }
        Matrix("encoder_projector.weight", units, width);
        Matrix("decoder.decoder_projector.weight", units, units);
        int durations = 0;
        if (_config.TryGetProperty("durations", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            if (values.EnumerateArray().Any(v => v.GetInt32() < 0))
                throw new NotSupportedException(TensorProgram.Incomplete);
            durations = values.GetArrayLength();
        }
        Matrix("joint.head.weight", vocab + durations, units);
        return Model(durations > 0 ? "parakeet_tdt" : "parakeet_rnnt",
            "automatic-speech-recognition", "audio-feature-extraction");
    }
}
