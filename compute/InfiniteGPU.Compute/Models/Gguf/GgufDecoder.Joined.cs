namespace InfiniteGPU.Compute.Models;

public static partial class GgufDecoder
{
    // GGML blocks never cross a logical row. Splitting on that axis preserves the
    // original quantized bytes, including scales, and the original volume.
    private static void ExpandJoined(Dictionary<string, GgufTensor> directory, int query, int expansion)
    {
        foreach (var item in directory.Values.Where(Joined).ToArray())
        {
            if (item.Dimensions.Length is not (1 or 2)) throw GgufHeader.Invalid();
            string suffix = item.Name.EndsWith(".bias", StringComparison.Ordinal) ? ".bias" : ".weight";
            long rows = item.Dimensions[0];
            ProjectionRange[] parts;
            if (item.Name.AsSpan(0, item.Name.Length - suffix.Length).EndsWith(".attn_qkv"))
            {
                string prefix = item.Name[..^(suffix.Length + 3)];
                parts = ProjectionRange.Attention(rows, query, prefix + "q" + suffix,
                    prefix + "k" + suffix, prefix + "v" + suffix);
            }
            else
            {
                if (rows != 2L * expansion) continue;
                string prefix = item.Name[..^(suffix.Length + 2)];
                parts = ProjectionRange.FeedForward(rows, prefix + "gate" + suffix, item.Name);
            }
            directory.Remove(item.Name);
            foreach (var part in parts)
            {
                var (offset, length, shape) = part.Slice(item.Offset, item.Length, item.Dimensions);
                if (!directory.TryAdd(part.Name, item with
                    { Name = part.Name, Offset = offset, Length = length, Dimensions = shape }))
                    throw GgufHeader.Invalid();
            }
        }

        static bool Joined(GgufTensor item) => item.Name.StartsWith("blk.", StringComparison.Ordinal) &&
            (item.Name.EndsWith(".attn_qkv.weight", StringComparison.Ordinal) ||
             item.Name.EndsWith(".attn_qkv.bias", StringComparison.Ordinal) ||
             item.Name.EndsWith(".ffn_up.weight", StringComparison.Ordinal) ||
             item.Name.EndsWith(".ffn_up.bias", StringComparison.Ordinal));
    }
}
