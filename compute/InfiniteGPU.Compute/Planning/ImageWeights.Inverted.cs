namespace InfiniteGPU.Compute.Planning;

internal static partial class ImageWeights
{
    private const string InvertedStem = "conv_stem.first_conv.convolution.weight";
    private const string ExpandedStem = "encoder.blocks.0.depthwise_conv.depthwise_conv.weight";

    private static string MobileRoot(HashSet<string> source, ImageWeightLayout layout)
    {
        string marker = layout switch
        {
            ImageWeightLayout.Inverted => InvertedStem,
            ImageWeightLayout.Expanded => ExpandedStem,
            _ => ""
        };
        if (marker.Length == 0) return "";
        string? prefix = null;
        foreach (string key in source)
            if (key.EndsWith(marker, StringComparison.Ordinal))
            {
                if (prefix != null) throw Invalid();
                prefix = key[..^marker.Length];
            }
        return prefix ?? throw Invalid();
    }

    private static string MobileBranch(HashSet<string> source, string root, string key, bool expanded)
    {
        if (key is "classifier.weight" or "classifier.bias") return "mobile.head." + key;
        if (key.StartsWith("segmentation_head.", StringComparison.Ordinal)) return MobileMask(key);
        if (!key.StartsWith(root, StringComparison.Ordinal)) throw Invalid();
        string[] fields = key[root.Length..].Split('.');
        string parameter = fields[^1];
        if (parameter is not ("weight" or "bias" or "running_mean" or "running_var")) throw Invalid();
        string path = expanded ? Expanded(fields) : Inverted(fields);
        return path + "." + parameter;

        string Expanded(string[] parts)
        {
            if (parts is ["embeddings", "convolution", _]) return "mobile.stem.conv";
            if (parts is ["embeddings", "batchnorm", _]) return "mobile.stem.norm";
            if (parts is ["encoder", "top_conv", _]) return "mobile.head.conv";
            if (parts is ["encoder", "top_bn", _]) return "mobile.head.norm";
            if (parts is not ["encoder", "blocks", _, _, _, _]) throw Invalid();
            int i = Index(parts[2]);
            bool wide = source.Contains($"{root}encoder.blocks.{i}.expansion.expand_conv.weight");
            string role = (parts[3], parts[4]) switch
            {
                ("expansion", "expand_conv") => "conv_pw",
                ("expansion", "expand_bn") => "bn1",
                ("depthwise_conv", "depthwise_conv") => "conv_dw",
                ("depthwise_conv", "depthwise_norm") => wide ? "bn2" : "bn1",
                ("squeeze_excite", "reduce") => "se.conv_reduce",
                ("squeeze_excite", "expand") => "se.conv_expand",
                ("projection", "project_conv") => wide ? "conv_pwl" : "conv_pw",
                ("projection", "project_bn") => wide ? "bn3" : "bn2",
                _ => throw Invalid()
            };
            return $"mobile.units.{i}.0.{role}";
        }

        string Inverted(string[] parts)
        {
            if (parts is ["conv_stem", "first_conv", "convolution", _]) return "mobile.stem.conv";
            if (parts is ["conv_stem", "first_conv", "normalization", _]) return "mobile.stem.norm";
            if (parts is ["conv_1x1", "convolution", _]) return "mobile.head.conv";
            if (parts is ["conv_1x1", "normalization", _]) return "mobile.head.norm";
            int i = parts switch
            {
                ["conv_stem", _, _, _] => 0,
                ["layer", var n, _, _, _] => checked(Index(n) + 1),
                _ => throw Invalid()
            };
            bool wide = i > 0 || source.Contains(root + "conv_stem.expand_1x1.convolution.weight");
            string role = (parts[^3], parts[^2]) switch
            {
                ("expand_1x1", "convolution") => "conv_pw",
                ("expand_1x1", "normalization") => "bn1",
                ("conv_3x3", "convolution") => "conv_dw",
                ("conv_3x3", "normalization") => wide ? "bn2" : "bn1",
                ("reduce_1x1", "convolution") => wide ? "conv_pwl" : "conv_pw",
                ("reduce_1x1", "normalization") => wide ? "bn3" : "bn2",
                _ => throw Invalid()
            };
            return $"mobile.units.{i}.0.{role}";
        }
    }
}
