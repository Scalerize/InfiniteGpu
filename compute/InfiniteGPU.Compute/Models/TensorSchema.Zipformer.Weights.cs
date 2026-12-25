using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private int ZipformerLayer(string prefix, ZipformerStack stack)
    {
        int d = stack.Width, k = stack.Kernel;
        long heads = stack.Heads;
        ZipLinear(prefix + "self_attn_weights.in_proj", heads * (2L * stack.Query + stack.Position), d);
        Matrix(prefix + "self_attn_weights.linear_pos.weight", heads * stack.Position, stack.Basis);
        int hidden = (int)Shape(prefix + "nonlin_attention.out_proj.weight", 2)[1];
        ZipLinear(prefix + "nonlin_attention.in_proj", 3L * hidden, d);
        ZipLinear(prefix + "nonlin_attention.out_proj", d, hidden);
        int expansion = ZipFeedForward(prefix + "feed_forward3", d);
        for (int i = 1; i <= 2; ++i)
        {
            expansion = Math.Max(expansion, ZipFeedForward(prefix + $"feed_forward{i}", d));
            ZipLinear(prefix + $"self_attn{i}.in_proj", heads * stack.Value, d);
            ZipLinear(prefix + $"self_attn{i}.out_proj", d, heads * stack.Value);
            string conv = prefix + $"conv_module{i}.";
            ZipLinear(conv + "in_proj", 2L * d, d);
            ZipLinear(conv + "out_proj", d, d);
            string depth = conv + "depthwise_conv.";
            ZipShape(depth + "causal_conv.weight", d, 1, k / 2 + 1);
            Vector(depth + "causal_conv.bias", d);
            ZipShape(depth + "chunkwise_conv.weight", d, 1, k);
            Vector(depth + "chunkwise_conv.bias", d);
            ZipShape(depth + "chunkwise_conv_scale", 2, d, k);
        }
        Vector(prefix + "bypass_mid.bypass_scale", d);
        Vector(prefix + "bypass.bypass_scale", d);
        Vector(prefix + "norm.bias", d);
        ZipScalar(prefix + "norm.log_scale");
        return expansion;
    }

    private int ZapformerLayer(string prefix, ZipformerStack stack)
    {
        int d = stack.Width;
        long heads = stack.Heads;
        string attn = prefix + "self_attn.";
        ZipLinear(attn + "qkp_in_proj", heads * (2L * stack.Query + stack.Position), d);
        ZipLinear(attn + "vg_in_proj", 3 * heads * stack.Value, d);
        ZipLinear(attn + "out_proj", d, heads * stack.Value);
        ZipShape(attn + "rel_pos.weight", heads, stack.Position, stack.Basis);
        Vector(attn + "weighted_mean.weights", heads * stack.Value);
        ZipScalar(attn + "in_norm.scale");
        ZipScalar(attn + "in_norm.eps");
        ZipScalar(prefix + "norm.offset");
        ZipScalar(prefix + "norm.scale");
        ZipScalar(prefix + "norm.ballast_frames");
        ZipScalar(prefix + "norm.ballast_rms");
        int expansion = ZipFeedForward(prefix + "feed_forward1", d);
        if (stack.Kernel > 0)
        {
            string conv = prefix + "conv_module.";
            ZipLinear(conv + "in_proj", 2L * d, d);
            ZipShape(conv + "depthwise_conv.weight", d, 1, stack.Kernel);
            Vector(conv + "weighted_mean.weights", d);
            ZipLinear(conv + "out_proj", d, d);
            expansion = Math.Max(expansion, ZipFeedForward(prefix + "feed_forward2", d));
        }
        return expansion;
    }

    private (int Vocabulary, int Width, int Context) ZipformerHead(int encoder, int languages)
    {
        long[] output = Shape("joiner.output_linear.weight", 2), embedding = Shape("decoder.embedding.weight", 2);
        int vocab = (int)output[0], units = (int)embedding[1];
        long joiner = output[1];
        if (embedding[0] < vocab) throw new NotSupportedException(TensorProgram.Incomplete);
        ZipLinear("joiner.encoder_proj", joiner, encoder);
        ZipLinear("joiner.decoder_proj", joiner, units);
        Vector("joiner.output_linear.bias", vocab);
        if (Has("joiner.duration_linear.weight"))
        {
            long durations = Shape("joiner.duration_linear.weight", 2)[0];
            if (durations < 2) throw new NotSupportedException(TensorProgram.Incomplete);
            ZipLinear("joiner.duration_linear", durations, joiner);
        }
        long[] kernel = Shape("decoder.conv.weight", 3);
        if (kernel[0] != units || units % kernel[1] != 0) throw new NotSupportedException(TensorProgram.Incomplete);
        int context = (int)kernel[2];
        if (Has("decoder.conv2_dw.weight"))
        {
            if (units % 2 != 0) throw new NotSupportedException(TensorProgram.Incomplete);
            int k = (int)Shape("decoder.conv2_dw.weight", 3)[2];
            ZipShape("decoder.conv2_dw.weight", units, 1, k);
            Vector("decoder.conv2_dw.bias", units);
            ZipLinear("decoder.conv2_in", units, units);
            Matrix("decoder.conv2_out.weight", units, units / 2);
            ZipScalar("decoder.conv2_gate.g");
            context = checked(context + k - 1);
        }
        if (Has("decoder.lstm.weight_ih_l0"))
        {
            long hidden = Shape("decoder.lstm.weight_hh_l0", 2)[1];
            Matrix("decoder.lstm.weight_ih_l0", 4 * hidden, units);
            Matrix("decoder.lstm.weight_hh_l0", 4 * hidden, hidden);
            Vector("decoder.lstm.bias_ih_l0", 4 * hidden);
            Vector("decoder.lstm.bias_hh_l0", 4 * hidden);
            Matrix("decoder.lstm_proj.weight", units, hidden);
            ZipScalar("decoder.lstm_gate_m.g");
        }
        if (Has("lang_dec.weight")) ZipLanguages("lang_dec.weight", units, languages);
        return (vocab, units, context);
    }
}
