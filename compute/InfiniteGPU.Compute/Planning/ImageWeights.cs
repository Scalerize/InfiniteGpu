using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Translate structural tensor roles at inspection and when rebuilding an index
/// from a pinned catalog entry. Payload offsets are identical to the original archive.</summary>
internal static partial class ImageWeights
{
    internal static ImageWeightLayout? Identify(IReadOnlyCollection<WeightSlice> tensors)
    {
        foreach (var t in tensors)
        {
            switch (Local(t.Name))
            {
                case "layer1.0.conv1.weight": return ImageWeightLayout.Residual;
                case "stages.0.blocks.0.conv_dw.weight": return ImageWeightLayout.Depthwise;
                case "blocks.0.attn.qkv.weight": return ImageWeightLayout.Patch;
                case "layers.0.blocks.0.attn.qkv.weight": return ImageWeightLayout.Window;
                case "conv_stem.weight": return ImageWeightLayout.Mobile;
                case var key when key.EndsWith(InvertedStem, StringComparison.Ordinal): return ImageWeightLayout.Inverted;
                case var key when key.EndsWith(ExpandedStem, StringComparison.Ordinal): return ImageWeightLayout.Expanded;
            }
        }
        return null;
    }

    private static string Local(string name) =>
        name.StartsWith("timm_model.", StringComparison.Ordinal) ? name["timm_model.".Length..] : name;

    internal static WeightSlice[] Canonical(ImageWeightLayout layout, WeightSlice[] input)
    {
        if (Identify(input) is not { } detected) return input;
        if (detected != layout) throw Invalid();
        var source = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in input)
            if (!source.Add(Local(t.Name))) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        string prefix = MobileRoot(source, layout);
        var mapped = new List<WeightSlice>(input.Length);
        foreach (var t in input)
        {
            string key = Local(t.Name);
            if (key.EndsWith(".num_batches_tracked", StringComparison.Ordinal)) continue;
            if (layout is ImageWeightLayout.Patch or ImageWeightLayout.Window)
            {
                Attention(t, key, source, layout == ImageWeightLayout.Window, Add);
                continue;
            }
            Add(layout switch
            {
                ImageWeightLayout.Residual => t with { Name = Residual(source, key) },
                ImageWeightLayout.Depthwise => Depthwise(t, key),
                ImageWeightLayout.Mobile => t with { Name = Mobile(key) },
                ImageWeightLayout.Inverted or ImageWeightLayout.Expanded => t with
                {
                    Name = MobileBranch(source, prefix, key, layout == ImageWeightLayout.Expanded)
                },
                _ => throw Invalid()
            });
        }
        return mapped.ToArray();

        void Add(WeightSlice result)
        {
            if (!names.Add(result.Name)) throw Invalid();
            mapped.Add(result);
        }
    }

    private static int Index(string value) =>
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out int index) && index >= 0 ? index : throw Invalid();

    private static NotSupportedException Invalid() =>
        new("The image checkpoint declares an unsupported or inconsistent tensor role.");
}
