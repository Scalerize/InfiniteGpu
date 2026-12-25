using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

public static partial class GgufDecoder
{
    private static JsonElement? Scaling(GgufHeader header)
    {
        string prefix = header.Architecture + ".rope.";
        string? kind = header.Text(prefix + "scaling.type");
        if (kind == null && header.Fields.ContainsKey(prefix + "scale_linear"))
            return JsonSerializer.SerializeToElement(new { type = "linear", factor = header.Real(prefix + "scale_linear", 1) });
        if (kind is null or "none") return null;
        if (kind != "linear") throw new NotSupportedException(TensorProgram.Incomplete);
        double factor = header.Real(prefix + "scaling.factor", 0);
        if (factor < 1) throw GgufHeader.Invalid();
        return JsonSerializer.SerializeToElement(new { type = kind, factor });
    }

    private static string[]? Windows(GgufHeader header, int layers, int window)
    {
        const string local = "sliding_attention", full = "full_attention";
        string key = header.Architecture + ".attention.sliding_window_pattern";
        if (window < 0) throw GgufHeader.Invalid();
        if (header.Fields.GetValueOrDefault(key) is bool[] pattern)
        {
            if (pattern.Length != layers || window == 0 && pattern.Contains(true)) throw GgufHeader.Invalid();
            return Array.ConvertAll(pattern, sliding => sliding ? local : full);
        }
        // Some conversions only retain the period implicitly defined by the GGUF operation set.
        int fallback = header.Architecture switch { "gemma2" => 2, "gemma3" => 6, _ => 0 };
        int period = header.Number(key, window == 0 ? 0 : fallback);
        if (period < 0 || window == 0 && period > 1) throw GgufHeader.Invalid();
        return period == 0 ? null : Enumerable.Range(1, layers).Select(i => i % period == 0 ? full : local).ToArray();
    }

    private static ResidualNormalization? ReadResiduals(GgufHeader header, int layers, int width, int heads,
        int headWidth, bool queryKeyNorm)
    {
        string prefix = header.Architecture + ".";
        double attention = header.Real(prefix + "attn_logit_softcapping", 0);
        double final = header.Real(prefix + "final_logit_softcapping", 0);
        if (header.Architecture is not ("gemma2" or "gemma3"))
        {
            if (attention != 0 || final != 0) throw new NotSupportedException(TensorProgram.Incomplete);
            return null;
        }
        if (queryKeyNorm != (header.Architecture == "gemma3")) throw GgufHeader.Invalid();

        // GGUF includes the unit offset in the stored normalization vectors. The two
        // 27B conventions use the unprojected width per head when no scale is present.
        bool unprojected = (header.Architecture, layers) is ("gemma2", 46) or ("gemma3", 62);
        double scalar = unprojected ? width / (double)heads : headWidth;
        double scale = header.Real(prefix + "attention.scale", 1 / Math.Sqrt(scalar));
        double local = header.Architecture == "gemma2" ? header.Real(prefix + "rope.freq_base", 10000) : 10000;
        return new(queryKeyNorm, "gelu_pytorch_tanh", Math.Sqrt(width), Math.Sqrt(headWidth) * scale,
            header.Real(prefix + "rope.freq_base_swa", local), null, UnitOffset: false,
            attention == 0 ? null : attention, final == 0 ? null : final);
    }
}
