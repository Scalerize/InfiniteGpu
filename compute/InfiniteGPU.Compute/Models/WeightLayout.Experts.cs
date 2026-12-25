using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public static partial class WeightLayout
{
    private static IEnumerable<TensorShape> Experts(ExpertGeometry experts, int layer, TransformerShape model)
    {
        int width = model.Width;
        string prefix = experts.Prefix(layer, model.LayerRoot);
        yield return new(prefix + "gate.weight", [experts.Count, width]);
        if (experts.CorrectionBias) yield return new(prefix + "gate.e_score_correction_bias", [experts.Count]);
        int channels = experts.Channels;
        for (int i = 0; i < (experts.Stacked ? 1 : experts.Count); i++)
        {
            var keys = experts.Keys(prefix, i);
            yield return new(keys.Gate, Shape(keys.Up == null ? 2L * channels : channels, width));
            if (keys.Up != null) yield return new(keys.Up, Shape(channels, width));
            yield return new(keys.Down, Shape(width, channels));
        }
        if (experts.SharedChannels == 0) yield break;
        if (!experts.SharedAdditive) yield return new(prefix + "shared_expert_gate.weight", [1, width]);
        prefix += experts.SharedPrefix;
        yield return new(prefix + "gate_proj.weight", [experts.SharedChannels, width]);
        yield return new(prefix + "up_proj.weight", [experts.SharedChannels, width]);
        yield return new(prefix + "down_proj.weight", [width, experts.SharedChannels]);

        long[] Shape(long rows, long columns) =>
            experts.Stacked ? [experts.Count, rows, columns] : [rows, columns];
    }
}
