using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

internal static partial class ImageWeights
{
    private static string Residual(HashSet<string> source, string key)
    {
        const string stem = "embedder.embedder.";
        const string conv = "convolution.";
        const string norm = "normalization.";
        string[] fields = key.Split('.');
        bool deep = source.Contains("conv1.0.weight");
        if (fields is ["fc", var parameter]) return "classifier.1." + parameter;
        if (fields is ["conv1", var kernel] && !deep) return stem + conv + kernel;
        if (fields is ["bn1", var scale]) return stem + (deep ? "layers.1." : "") + norm + scale;
        if (fields is ["conv1", var op, var transform] && deep)
            return stem + (op switch
            {
                "0" => conv, "1" => norm, "3" => "layers.0." + conv,
                "4" => "layers.0." + norm, "6" => "layers.1." + conv,
                _ => throw Invalid()
            }) + transform;

        if (fields.Length is not (4 or 5) || !fields[0].StartsWith("layer", StringComparison.Ordinal))
            throw Invalid();
        int group = Index(fields[0][5..]) - 1;
        if (group < 0) throw Invalid();
        string unit = $"encoder.stages.{group}.layers.{Index(fields[1])}.";
        if (fields is [_, _, "downsample", var branch, var part])
        {
            bool average = source.Contains(fields[0] + "." + fields[1] + ".downsample.2.running_mean");
            int role = Index(branch) - (average ? 1 : 0);
            return unit + (average ? "shortcut.average." : "shortcut.") +
                (role switch { 0 => conv, 1 => norm, _ => throw Invalid() }) + part;
        }
        if (fields.Length != 4) throw Invalid();
        string module = fields[2] switch
        {
            "conv1" => "0." + conv, "conv2" => "1." + conv, "conv3" => "2." + conv,
            "bn1" => "0." + norm, "bn2" => "1." + norm, "bn3" => "2." + norm,
            _ => throw Invalid()
        };
        return unit + "layer." + module + fields[3];
    }

    private static WeightSlice Depthwise(WeightSlice t, string key)
    {
        string[] fields = key.Split('.');
        if (fields is ["stem", "0", var first]) return t with { Name = "embeddings.patch_embeddings." + first };
        if (fields is ["stem", "1", var norm]) return t with { Name = "embeddings.layernorm." + norm };
        if (fields is ["head", "norm", var last]) return t with { Name = "layernorm." + last };
        if (fields is ["head", "fc", var classifier]) return t with { Name = "classifier." + classifier };
        if (fields is not ["stages", _, ..]) throw Invalid();
        string stage = $"encoder.stages.{Index(fields[1])}.";
        if (fields is [_, _, "downsample", "0" or "1", var parameter])
            return t with { Name = stage + "downsampling_layer." + fields[3] + "." + parameter };
        if (fields is not [_, _, "blocks", _, _, ..]) throw Invalid();
        string unit = stage + $"layers.{Index(fields[3])}.";
        var dimensions = t.Dimensions;
        string role = fields switch
        {
            [_, _, _, _, "conv_dw", var value] => "dwconv." + value,
            [_, _, _, _, "norm", var value] => "layernorm." + value,
            [_, _, _, _, "gamma"] => "layer_scale_parameter",
            [_, _, _, _, "mlp", "fc1", var value] => "pwconv1." + value,
            [_, _, _, _, "mlp", "fc2", var value] => "pwconv2." + value,
            [_, _, _, _, "mlp", "grn", var value] => "grn." + value,
            _ => throw Invalid()
        };
        if (role is "pwconv1.weight" or "pwconv2.weight" && dimensions is [var rows, var columns, 1, 1])
            dimensions = [rows, columns];
        if (role is "grn.weight" or "grn.bias" && dimensions is [var width]) dimensions = [1, 1, 1, width];
        if (role == "layer_scale_parameter" && dimensions is [var count, 1, 1]) dimensions = [count];
        if (t.SourceLayout != null && dimensions != t.Dimensions) throw Invalid();
        return t with { Name = unit + role, Dimensions = dimensions };
    }
}
