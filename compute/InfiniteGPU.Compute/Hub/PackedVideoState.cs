using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Single-state video exporters store stacked Q, K, V rows and
/// gate-first feed-forward weights. Retain the physical rows so scales and
/// packed data never need an expanded checkpoint or a second local copy.</summary>
internal static partial class PackedVideoState
{
    internal static bool Matches(IReadOnlyDictionary<string, WeightSlice> source) => Matches(source.ContainsKey) || Separated(source);

    internal static bool Separated(IReadOnlyDictionary<string, WeightSlice> source) =>
        source.ContainsKey("proj_in.weight") && source.ContainsKey("audio_proj_in.weight") &&
        source.ContainsKey("context_embedder.weight") && source.ContainsKey("transformer_blocks.0.attn.to_q.weight") &&
        source.ContainsKey("transformer_blocks.0.adaln_proj.linear.weight") && source.ContainsKey("proj_out.weight");

    [GeneratedRegex(@"\A(?:transformer_blocks|token_refiner\.refiner_blocks)\.[0-9]+\.(?:norm[12]|attn\.norm_[qk])\.weight\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DirectNorm();

    private static string DirectName(string key)
    {
        if (DirectNorm().IsMatch(key) || key is "token_refiner.final_norm.weight" or "norm_out.norm.weight")
            return "transformer." + key;
        int split = key.LastIndexOf('.');
        if (split > 0 && key[split..] is ".weight" or ".bias" &&
            (PackedProjections.IsDirect(key[..split]) || key[..split] is "proj_in" or "proj_out" or
                "audio_proj_in" or "audio_proj_out" or "time_embedder.linear_1" or "time_embedder.linear_2"))
            return "transformer." + key;
        throw new NotSupportedException("Unexpected operation in the selected video transformer.");
    }

    internal static bool Matches(Func<string, bool> has) =>
        has("video_patch_proj.weight") && has("audio_patch_proj.weight") &&
        has("condition_proj.weight") && has("blocks.0.attn.qkv_proj.weight") &&
        has("blocks.0.adaln_proj.linear.weight") && has("final_layer.video_out.weight");

    internal static ComponentCheckpoint Combined(ProjectionEncoding encoding, bool separated = false, AmaDirectory? layout = null)
    {
        string Canonical(string key) => CalibratedProjection.Name(separated ? DirectName(key) : Translate(key), encoding);
        return new("transformer", layout?.State(Canonical) ?? new ComponentState("", Canonical));
    }

    internal static PackedGeometry Read(PackedGeometry baseModel, IReadOnlyDictionary<string, WeightSlice> source)
    {
        if (!Matches(source)) throw new NotSupportedException("A packed denoiser requires all three modalities.");
        if (Separated(source)) return baseModel;
        var result = baseModel with { Stacked = true };
        if (source.TryGetValue("rope.inv_freq", out var frequencies) &&
            (frequencies.Dimensions is not [var count] || count != baseModel.RotaryPairs))
            throw new NotSupportedException("The selected source uses a different rotary basis.");
        if (!source.TryGetValue("adaln_t_table", out var table)) return result;
        if (table.DType is not ("F32" or "F16" or "BF16") ||
            table.Dimensions is not [>= 2 and <= 65536, >= 1 and <= 4096] ||
            source.Keys.Any(k => k.StartsWith("time_embedder.", StringComparison.Ordinal)))
            throw new NotSupportedException("A sampled time curve must be unambiguous and bounded.");
        return result with
        {
            CurveRows = (int)table.Dimensions[0], TimeWidth = (int)table.Dimensions[1], Frequency = 0, TimeHidden = 0
        };
    }

    private static readonly Dictionary<string, string> Roots = new(StringComparer.Ordinal)
    {
        ["condition_proj"] = "context_embedder",
        ["final_layer.adaln_proj.linear"] = "norm_out.linear"
    };

    private static readonly Dictionary<string, string> Residual = new(StringComparer.Ordinal)
    {
        ["attn.qkv_proj"] = "attn.qkv_proj", ["attn.out_proj"] = "attn.to_out.0",
        ["mlp.fc1"] = "ff.net.0.proj", ["mlp.fc2"] = "ff.net.2"
    };

    private static readonly IndexedModules[] Blocks =
    [
        new("blocks.", "transformer_blocks.", new Dictionary<string, string>(Residual, StringComparer.Ordinal)
        {
            ["adaln_proj.linear"] = "adaln_proj.linear"
        }),
        new("token_refiner.blocks.", "token_refiner.refiner_blocks.", Residual)
    ];

    [GeneratedRegex(@"\A(?:token_refiner\.)?blocks\.[0-9]+\.(?:norm[12]|attn\.[qk]_norm)\.weight\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex NormalizationPattern();

    internal static bool IsProjection(string name) => BlockProjection(name) != null;

    internal static string? AdapterProjection(string name) => Roots.GetValueOrDefault(name) ?? BlockProjection(name);

    internal static IEnumerable<KeyValuePair<string, string>> Candidates(IReadOnlySet<string> modules) =>
        Roots.Concat(Blocks.SelectMany(group => group.At(modules)));

    private static string? BlockProjection(string name)
    {
        foreach (var group in Blocks)
            if (group.Translate(name) is { } target) return target;
        return null;
    }

    private static string LayerParameter(string key)
    {
        int dot = key.LastIndexOf('.');
        if (dot > 0 && BlockProjection(key[..dot]) is { } target)
        {
            bool allowed = key[(dot + 1)..] switch
            {
                "weight" or "weight_scale" or "weight_scale_2" or "weight_s_rel" or "weight_s_channel" or
                    "weight_sign_in" or "comfy_quant" => true,
                "bias" => key.EndsWith(".adaln_proj.linear.bias", StringComparison.Ordinal),
                _ => false
            };
            if (allowed) return target + key[dot..];
        }
        if (!NormalizationPattern().IsMatch(key))
            throw new NotSupportedException("Unexpected operation in the selected video transformer.");
        string layer = key.StartsWith("blocks.", StringComparison.Ordinal) ? "transformer_" + key :
            "token_refiner.refiner_blocks." + key["token_refiner.blocks.".Length..];
        return layer.Replace(".attn.q_norm.", ".attn.norm_q.", StringComparison.Ordinal)
            .Replace(".attn.k_norm.", ".attn.norm_k.", StringComparison.Ordinal);
    }

    internal static string Translate(string source)
    {
        // The Diffusers rotary basis is a non-persistent buffer entirely
        // determined by the verified frequency count and theta.
        if (source == "rope.inv_freq") return "unused." + source;
        string key = source switch
        {
            "adaln_t_table" or "token_refiner.final_norm.weight" => source,
            _ when source.StartsWith("blocks.", StringComparison.Ordinal) ||
                source.StartsWith("token_refiner.blocks.", StringComparison.Ordinal) => LayerParameter(source),
            _ => Rename(source)
        };
        return "transformer." + key;
    }

    private static string Rename(string key)
    {
        int split = key.LastIndexOf('.');
        if (split <= 0 || key[split..] is not (".weight" or ".bias") || key == "final_layer.norm.bias")
            throw new NotSupportedException(TensorProgram.Incomplete);
        string module = key[..split];
        string name = Roots.GetValueOrDefault(module) ?? (module switch
        {
            "time_embedder.proj_in" => "time_embedder.linear_1",
            "time_embedder.proj_out" => "time_embedder.linear_2",
            "video_patch_proj" => "proj_in",
            "audio_patch_proj" => "audio_proj_in",
            "final_layer.norm" => "norm_out.norm",
            "final_layer.video_out" => "proj_out",
            "final_layer.audio_out" => "audio_proj_out",
            _ => throw new NotSupportedException("An additional operation is present in the packed state.")
        });
        return name + key[split..];
    }
}
