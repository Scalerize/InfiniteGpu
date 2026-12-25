namespace InfiniteGPU.Compute.Planning;

internal static partial class ImageWeights
{
    private static string Mobile(string key)
    {
        if (key.StartsWith("segmentation_head.", StringComparison.Ordinal)) return MobileMask(key);
        var fields = key.Split('.');
        string parameter = fields[^1];
        if (parameter is not ("weight" or "bias" or "running_mean" or "running_var")) throw Invalid();
        string path = fields switch
        {
            ["conv_stem", _] => "mobile.stem.conv",
            ["bn1", _] => "mobile.stem.norm",
            ["conv_head", _] => "mobile.head.conv",
            ["bn2", _] => "mobile.head.norm",
            ["classifier", _] => "mobile.head.classifier",
            ["blocks", var group, var index, "bn1" or "bn2" or "bn3" or "conv" or "conv_dw" or "conv_pw"
                or "conv_exp" or "conv_pwl", _] => $"mobile.units.{Index(group)}.{Index(index)}.{fields[3]}",
            ["blocks", var group, var index, "se", "conv_expand" or "conv_reduce", _] =>
                $"mobile.units.{Index(group)}.{Index(index)}.se.{fields[4]}",
            _ => throw Invalid()
        };
        return path + "." + parameter;
    }

    private static string MobileMask(string key)
    {
        if (key.Split('.') is not (["segmentation_head", "conv_pool" or "conv_aspp" or "conv_projection" or "classifier",
            "convolution", "weight" or "bias"] or ["segmentation_head", "conv_pool" or "conv_aspp" or "conv_projection",
            "normalization", "weight" or "bias" or "running_mean" or "running_var"])) throw Invalid();
        return "mobile.mask." + key["segmentation_head.".Length..];
    }
}
