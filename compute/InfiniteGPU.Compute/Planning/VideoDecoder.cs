using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public readonly record struct VideoDecoderLevel(int Input, int Channels, int Output, int Residuals, bool Spatial,
    bool Temporal, bool Shortcut);

/// <summary>One entry projection, independently assignable resolution levels, and one RGB projection.
/// A temporal expansion maps F to 1 + 2 * (F - 1), preserving the reference frame.</summary>
public sealed partial record VideoDecoder(int Latent, int Width, int Patch, VideoDecoderLevel[] Levels)
{
    internal const string Root = "vae.decoder.";
    internal const string Scales = Root + "up_blocks.";
    [JsonIgnore] public int Blocks => checked(Levels.Length + 2);

    public static int BlockOf(string name, int blocks)
    {
        if (name.StartsWith("vae.post_quant_conv.", StringComparison.Ordinal) ||
            name.StartsWith(Root + "conv_in.", StringComparison.Ordinal) ||
            name.StartsWith(Root + "mid_block.", StringComparison.Ordinal)) return 0;
        if (name.StartsWith(Root + "norm_out.", StringComparison.Ordinal) ||
            name.StartsWith(Root + "conv_out.", StringComparison.Ordinal)) return blocks - 1;
        if (name.StartsWith(Scales, StringComparison.Ordinal) && PipelineNetwork.Layer(name, Scales) is { } level &&
            (uint)level < (uint)(blocks - 2)) return level + 1;
        return PipelineNetwork.Unused;
    }

    public static int TemporalScale(int factors, int level, bool[]? downsample)
    {
        if (factors < 1 || level < 0) throw new InvalidDataException("Invalid temporal scale.");
        int scale = 1;
        for (int i = 0; i < level; ++i)
        {
            bool expand = downsample == null ? scale < factors : i < downsample.Length && downsample[^(i + 1)];
            if (expand) scale = checked(2 * scale);
        }
        if (factors % scale != 0) throw new InvalidDataException("Invalid temporal scale.");
        return scale;
    }
}
