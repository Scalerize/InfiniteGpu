using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private WindowImage ImageWindows(string root, int height, int width, int patch, int[] depths,
        int[] widths, bool direct, int[]? continuous)
    {
        string stem = root + "embeddings.";
        Dimension("num_channels", 3);
        ImageNorm(stem + "norm", widths[0]);
        ImageBias(stem + "patch_embeddings.projection", widths[0]);
        bool position = Has(stem + "position_embeddings");
        if (ImageOption("use_absolute_embeddings", position) != position)
            throw new NotSupportedException(TensorProgram.Incomplete);
        if (position)
        {
            long rows = checked((long)((height - 1) / patch + 1) * ((width - 1) / patch + 1));
            if (!Shape(stem + "position_embeddings", 3).AsSpan().SequenceEqual([1L, rows, widths[0]]))
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        int classes = Has("classifier.weight") ? (int)Shape("classifier.weight", 2)[0] : 0;
        if (classes > 0) ImageLinear("classifier", classes, widths[^1]);
        WindowLevel[]? outputs = null;
        if (FeatureBackbone)
        {
            if (classes != 0) throw new NotSupportedException(TensorProgram.Incomplete);
            var levels = ImageLevels(depths.Length, out var names);
            outputs = new WindowLevel[levels.Length];
            for (int i = 0; i < levels.Length; ++i)
            {
                int level = levels[i];
                string norm = "hidden_states_norms." + names[level];
                if (Has(root + norm + ".weight")) norm = root + norm;
                bool normalize = continuous == null || Has(norm + ".weight");
                if (normalize) ImageNorm(norm, widths[Math.Max(0, level - 1)]);
                outputs[i] = new(depths.Take(level).Sum(), normalize ? norm : null);
            }
        }
        else ImageNorm(root + "layernorm", widths[^1]);
        return new(width, classes, direct, position, outputs, continuous, continuous == null ? null : PretrainedWindows(depths.Length));
    }

    private WindowScale[] PretrainedWindows(int count)
    {
        var result = new WindowScale[count];
        if (!_config.TryGetProperty("pretrained_window_sizes", out var sizes) || sizes.ValueKind == JsonValueKind.Null)
            return result;
        if (sizes.ValueKind != JsonValueKind.Array || sizes.GetArrayLength() < count)
            throw new NotSupportedException(TensorProgram.Incomplete);
        static int Value(JsonElement field) => field.ValueKind == JsonValueKind.Number &&
            field.TryGetInt32(out int n) && (n == 0 || n > 1) ? n : throw new NotSupportedException(TensorProgram.Incomplete);
        for (int i = 0; i < count; ++i)
        {
            var size = sizes[i];
            result[i] = size.ValueKind == JsonValueKind.Array && size.GetArrayLength() == 2
                ? new(Value(size[0]), Value(size[1])) : new(Value(size), Value(size));
        }
        return result;
    }

    private int BiasHeads(string path, int[]? continuous, int group, ref int window)
    {
        if (continuous != null)
        {
            int heads = (int)Shape(path + "logit_scale", 3)[0];
            continuous[group] = (int)Shape(path + "continuous_position_bias_mlp.0.weight", 2)[0];
            if (group == 0) window = Number("window_size");
            if (window < 1) throw new NotSupportedException(TensorProgram.Incomplete);
            return heads;
        }
        var shape = Shape(path + "relative_position_bias_table", 2);
        if (group == 0) window = checked((SquareRoot(shape[0]) + 1) / 2);
        return (int)shape[1];
    }

    private void WindowBias(string path, int heads, int side, int[]? continuous, int group)
    {
        if (continuous == null)
        {
            long length = checked((2L * side - 1) * (2L * side - 1));
            Matrix(path + "relative_position_bias_table", length, heads);
            return;
        }
        if (!Shape(path + "logit_scale", 3).AsSpan().SequenceEqual([heads, 1L, 1L]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        int hidden = continuous[group];
        ImageLinear(path + "continuous_position_bias_mlp.0", hidden, 2);
        ImageLinear(path + "continuous_position_bias_mlp.2", heads, hidden);
    }
}
