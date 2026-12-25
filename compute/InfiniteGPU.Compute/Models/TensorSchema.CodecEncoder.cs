using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? CodecEncoder()
    {
        if (Prefix("encoder.block.0.res_unit1.snake1.alpha") is { } periodic &&
            HasWaveformKernel(periodic + "encoder.conv1.")) return PeriodicEncoder(periodic + "encoder.");
        if (!_config.TryGetProperty("upsampling_ratios", out _) || !AnyEnding(".lstm.weight_ih_l0")) return null;
        var prefix = Prefix("encoder.layers.0.conv.weight") ?? Prefix("encoder.layers.0.conv.weight_v") ??
            Prefix("encoder.layers.0.conv.parametrizations.weight.original1");
        if (prefix == null) return null;
        return RecurrentEncoder(prefix + "encoder.layers.");
    }

    private bool HasWaveformKernel(string path) => Has(path + "weight") || Has(path + "weight_v") ||
        Has(path + "parametrizations.weight.original1");

    private TensorProgram RecurrentEncoder(string root)
    {
        int channels = Number("audio_channels", 1), residuals = Number("num_residual_layers", 1);
        int memories = Number("num_lstm_layers", 2), growth = Number("dilation_growth_rate", 2);
        int[] ratios = PositiveList(_config, "upsampling_ratios");
        if (channels < 1 || memories < 1 || residuals < 0 || growth < 1 ||
            residuals > _tensors.Count || memories > _tensors.Count) throw new NotSupportedException(TensorProgram.Incomplete);
        bool group = Has(root + "0.norm.weight");
        if (_config.TryGetProperty("norm_type", out var norm) && norm.GetString() != (group ? "time_group_norm" : "weight_norm"))
            throw new NotSupportedException(TensorProgram.Unknown);
        var layers = new List<CodecLayer>();
        int index = 0;
        var first = CodecConvolution(root + index++ + ".", CodecOperation.Input, channels, 1, group);
        layers.Add(first);
        Dimension("num_filters", first.Width);
        Dimension("kernel_size", first.Kernel);
        int width = first.Width;
        foreach (int stride in ratios.Reverse())
        {
            int dilation = 1;
            for (int j = 0; j < residuals; ++j)
            {
                string key = root + index++ + ".";
                var inner = CodecConvolution(key + "block.1.", CodecOperation.Residual, width, 1, group);
                var outer = CodecConvolution(key + "block.3.", CodecOperation.Residual, inner.Width, 1, group);
                if (outer.Width != width || outer.Kernel != 1) throw new NotSupportedException(TensorProgram.Incomplete);
                Dimension("residual_kernel_size", inner.Kernel);
                if (HasWaveformKernel(key + "shortcut.conv."))
                {
                    var skip = CodecConvolution(key + "shortcut.", CodecOperation.Residual, width, 1, group);
                    if (skip.Width != width || skip.Kernel != 1) throw new NotSupportedException(TensorProgram.Incomplete);
                }
                else if (!_config.TryGetProperty("use_conv_shortcut", out var enabled) || enabled.GetBoolean())
                    throw new NotSupportedException(TensorProgram.Incomplete);
                layers.Add(new(key, CodecOperation.Residual, width, width, inner.Kernel, Dilation: dilation, Hidden: inner.Width));
                if (j + 1 < residuals) dilation = checked(dilation * growth);
            }
            ++index; // Activation without parameters.
            var down = CodecConvolution(root + index++ + ".", CodecOperation.Downsample, width, stride, group);
            layers.Add(down);
            width = down.Width;
        }
        string memory = root + index + ".lstm.";
        for (int i = 0; i < memories; ++i)
        {
            Matrix(memory + $"weight_hh_l{i}", 4L * width, width);
            Matrix(memory + $"weight_ih_l{i}", 4L * width, width);
            foreach (string key in new[] { $"bias_hh_l{i}", $"bias_ih_l{i}" })
                if (Has(memory + key)) Vector(memory + key, 4L * width);
            layers.Add(new(memory, CodecOperation.Memory, width, width, 1, RecurrentIndex: i));
        }
        var output = CodecConvolution(root + (index + 2) + ".", CodecOperation.Output, width, 1, group);
        layers.Add(output);
        Dimension("last_kernel_size", output.Kernel);
        return BindCodec(layers, channels, memories, group, false);
    }

    private TensorProgram PeriodicEncoder(string root)
    {
        int[] ratios = PositiveList(_config, "downsampling_ratios");
        var layers = new List<CodecLayer>();
        var first = CodecConvolution(root + "conv1.", CodecOperation.Input, 1, 1, false, "");
        layers.Add(first);
        Dimension("encoder_hidden_size", first.Width);
        int width = first.Width;
        for (int i = 0; i < ratios.Length; ++i)
        {
            string key = root + $"block.{i}.";
            int dilation = 1;
            for (int j = 1; j <= 3; j++)
            {
                string unit = key + $"res_unit{j}.";
                PeriodicShape(unit + "snake1.alpha", width);
                PeriodicShape(unit + "snake2.alpha", width);
                var a = CodecConvolution(unit, CodecOperation.Residual, width, 1, false, "conv1.");
                var b = CodecConvolution(unit, CodecOperation.Residual, width, 1, false, "conv2.");
                if (a.Width != width || b.Width != width || b.Kernel != 1 || a.Kernel % 2 == 0)
                    throw new NotSupportedException(TensorProgram.Incomplete);
                layers.Add(a with { Dilation = dilation, Hidden = width });
                dilation *= 3;
            }
            PeriodicShape(key + "snake1.alpha", width);
            var down = CodecConvolution(key, CodecOperation.Downsample, width, ratios[i], false, "conv1.");
            if (down.Kernel != 2L * ratios[i]) throw new NotSupportedException(TensorProgram.Incomplete);
            layers.Add(down);
            width = down.Width;
        }
        PeriodicShape(root + "snake1.alpha", width);
        layers.Add(CodecConvolution(root, CodecOperation.Output, width, 1, false, "conv2."));
        return BindCodec(layers, 1, 0, false, true);
    }

    private void PeriodicShape(string name, int width)
    {
        if (!Shape(name, 3).AsSpan().SequenceEqual([1L, width, 1]))
            throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private TensorProgram BindCodec(List<CodecLayer> layers, int channels, int memories, bool group, bool snake)
    {
        int rate = Positive(_config, "sampling_rate");
        bool causal = !snake && (!_config.TryGetProperty("use_causal_conv", out var mode) || mode.GetBoolean());
        bool normalize = _config.TryGetProperty("normalize", out var scale) && scale.GetBoolean();
        string? pad = snake ? "constant" : _config.TryGetProperty("pad_mode", out var padding)
            ? padding.GetString() : "reflect";
        if (pad is not ("constant" or "reflect")) throw new NotSupportedException(TensorProgram.Unknown);
        double seconds = _config.TryGetProperty("chunk_length_s", out var part) &&
            part.ValueKind == JsonValueKind.Number ? part.GetDouble() : 0;
        double overlap = _config.TryGetProperty("overlap", out var shared) &&
            shared.ValueKind == JsonValueKind.Number ? shared.GetDouble() : 0;
        int chunk = checked((int)(seconds * rate));
        if (seconds < 0 || overlap is < 0 or >= 1 || chunk == 0 && (group || !causal && memories != 0 || normalize))
            throw new NotSupportedException(TensorProgram.Unknown);
        int step = chunk == 0 ? 0 : Math.Max(1, (int)((1d - overlap) * chunk));
        checked
        {
            long left = 0, right = 0;
            int hop = 1;
            foreach (var layer in layers)
            {
                if (layer.Operation == CodecOperation.Memory) break;
                long total = (long)(layer.Kernel - 1) * layer.Dilation + 1 - layer.Stride;
                long before = causal ? total : (total + 1) / 2;
                left += before * hop;
                right += (total - before) * hop;
                hop *= layer.Stride;
            }
            Dimension("hidden_size", layers[^1].Width);
            var geometry = new CodecEncoderGeometry([.. layers], rate, channels, hop,
                (int)((left + hop - 1) / hop), (int)((right + hop - 1) / hop), chunk, step,
                memories, causal, pad == "reflect", normalize, group, snake);
            Resolved[CodecEncoderGeometry.Implementation] = JsonSerializer.SerializeToNode(geometry, WindowGeometry.Options);
            return Model(CodecEncoderGeometry.Implementation, "audio-feature-extraction");
        }
    }

    private CodecLayer CodecConvolution(string path, CodecOperation op, int input, int stride, bool group,
        string suffix = "conv.", bool transpose = false)
    {
        string key = path + suffix;
        var name = Has(key + "weight") ? key + "weight" : Has(key + "weight_v") ? key + "weight_v" :
            key + "parametrizations.weight.original1";
        long[] shape = Shape(name, 3);
        if (shape[transpose ? 0 : 1] != input || shape[2] < stride) throw new NotSupportedException(TensorProgram.Incomplete);
        int output = (int)shape[transpose ? 1 : 0];
        if (name != key + "weight")
        {
            string scale = name.EndsWith("_v", StringComparison.Ordinal)
                ? key + "weight_g" : key + "parametrizations.weight.original0";
            if (!Shape(scale, 3).AsSpan().SequenceEqual([shape[0], 1L, 1]))
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        if (Has(key + "bias")) Vector(key + "bias", output);
        if (group)
        {
            Vector(path + "norm.weight", output);
            Vector(path + "norm.bias", output);
        }
        return new(path, op, input, output, (int)shape[2], stride);
    }
}
