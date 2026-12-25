using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Head counts cannot be inferred from a square projection. Prefer declared
/// head counts or widths. Only the standard ViT and DeiT patch conventions imply 64.</summary>
internal static class TimmAttention
{
    internal static int Heads(JsonElement config, WeightSlice[] weights)
    {
        var kernel = weights.SingleOrDefault(t => t.Name == "embeddings.patch_embeddings.projection.weight");
        if (kernel?.Dimensions is not [> 0 and <= int.MaxValue, 3, > 0, > 0])
            throw new NotSupportedException(TensorProgram.Incomplete);
        int width = (int)kernel.Dimensions[0];
        int? count = null;
        Read(config);
        if (config.TryGetProperty("model_args", out var args)) Read(args);
        if (count != null) return count.Value;
        if (config.TryGetProperty("architecture", out var spec) && spec.ValueKind == JsonValueKind.String &&
            Standard(spec.GetString()!.Split('_'), width)) return width / 64;
        throw new NotSupportedException("The selected patch encoder requires an explicit attention head count.");

        void Read(JsonElement source)
        {
            if (source.ValueKind != JsonValueKind.Object) throw new NotSupportedException(TensorProgram.Incomplete);
            foreach (string key in new[] { "num_heads", "num_attention_heads", "head_dim" })
            {
                if (!source.TryGetProperty(key, out var field)) continue;
                if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt32(out int n) || n < 1 || width % n != 0)
                    throw new NotSupportedException(TensorProgram.Incomplete);
                int declared = key == "head_dim" ? width / n : n;
                if ((count ??= declared) != declared) throw new NotSupportedException(TensorProgram.Incomplete);
            }
        }
    }

    private static bool Standard(string[] fields, int width)
    {
        if (fields is not (["vit" or "deit", _, _, _] or ["deit", _, "distilled", _, _]) ||
            !fields[^2].StartsWith("patch", StringComparison.Ordinal) ||
            !int.TryParse(fields[^2].AsSpan(5), out int patch) || patch <= 0 ||
            !int.TryParse(fields[^1], out int resolution) || resolution < patch)
            return false;
        return (fields[1], width) is ("tiny", 192) or ("small", 384) or ("base", 768) or ("large", 1024);
    }
}
