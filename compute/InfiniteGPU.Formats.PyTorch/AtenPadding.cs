using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static TensorPadding PaddingCall(string name, int rank, AtenArguments args)
    {
        BorderMode mode = name switch
        {
            "constant_pad_nd" => BorderMode.Constant,
            "reflection_pad1d" or "reflection_pad2d" or "reflection_pad3d" => BorderMode.Reflect,
            "replication_pad1d" or "replication_pad2d" or "replication_pad3d" => BorderMode.Edge,
            "_pad_circular" => BorderMode.Wrap,
            // Pinned torch 2.10 at::padding_mode values.
            "_pad_enum" => args.Integer("mode", -1) switch
            {
                0 => BorderMode.Reflect, 1 => BorderMode.Edge, 2 => BorderMode.Wrap, 3 => BorderMode.Constant,
                _ => throw Unsupported()
            },
            "pad" => args.Get("mode") switch
            {
                null or AtenText { Value: "constant" } => BorderMode.Constant,
                AtenText { Value: "reflect" } => BorderMode.Reflect,
                AtenText { Value: "replicate" } => BorderMode.Edge,
                AtenText { Value: "circular" } => BorderMode.Wrap,
                _ => throw Unsupported()
            },
            _ => throw Unsupported()
        };
        bool fixedRank = name.StartsWith("reflection_pad", StringComparison.Ordinal) ||
            name.StartsWith("replication_pad", StringComparison.Ordinal);
        long[] source = args.Axes(fixedRank ? "padding" : "pad");
        int axes = source.Length / 2;
        if (source.Length == 0 || source.Length % 2 != 0 || axes > rank ||
            fixedRank && name[^2] - '0' != axes ||
            mode != BorderMode.Constant && (axes > 3 || rank - axes is not (1 or 2)))
            throw Invalid();
        if (mode != BorderMode.Constant && args.Get("value") is not (null or AtenNone))
            throw Unsupported();
        float value = args.Get("value") is null or AtenNone ? 0 : FloatLiteral(args.Get("value"));
        // ATen enumerates pairs from the last axis. The common descriptor stores
        // all leading counts followed by all trailing counts in increasing axis order.
        var pads = new long[rank * 2];
        for (int i = 0; i < axes; ++i)
        {
            pads[rank - 1 - i] = source[2 * i];
            pads[2 * rank - 1 - i] = source[2 * i + 1];
        }
        return new(pads, mode, value);
    }
}
