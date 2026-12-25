namespace InfiniteGPU.Compute.Models;

public static partial class WeightLayout
{
    private static long[] DepthwiseShape(int channels, int kernel, bool channelsLast) =>
        channelsLast ? [channels, kernel, 1] : [channels, 1, kernel];

    internal static IEnumerable<TensorShape> Recurrent(DeltaGeometry geometry, string name, int hidden)
    {
        var prefix = name + "linear_attn.";
        if (geometry.JointProjection)
            yield return new(prefix + "in_proj_qkvz.weight", [geometry.ConvWidth + (long)geometry.ValueWidth, hidden]);
        else
        {
            yield return new(prefix + "in_proj_qkv.weight", [geometry.ConvWidth, hidden]);
            yield return new(prefix + "in_proj_z.weight", [geometry.ValueWidth, hidden]);
        }
        if (geometry.JointRates)
            yield return new(prefix + "in_proj_ba.weight", [geometry.ValueHeads * 2L, hidden]);
        else
        {
            yield return new(prefix + "in_proj_b.weight", [geometry.ValueHeads, hidden]);
            yield return new(prefix + "in_proj_a.weight", [geometry.ValueHeads, hidden]);
        }
        yield return new(prefix + "conv1d.weight", !geometry.RawParameters
            ? [geometry.ConvWidth, geometry.Kernel]
            : DepthwiseShape(geometry.ConvWidth, geometry.Kernel, geometry.ChannelsLast));
        yield return new(prefix + (geometry.RawParameters ? "A_log" : "decay"), [geometry.ValueHeads]);
        yield return new(prefix + "dt_bias", [geometry.ValueHeads]);
        yield return new(prefix + "norm.weight", [geometry.Channels]);
        yield return new(prefix + "out_proj.weight", [hidden, geometry.ValueWidth]);
    }
}
