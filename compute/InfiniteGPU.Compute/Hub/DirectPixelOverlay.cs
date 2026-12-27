using System.Globalization;
using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>A direct RGB export contains an adapter, replacement projections,
/// a new output norm and a windowed pixel decoder. Every physical tensor must
/// have exactly one use. None may silently fall through to the ordinary VAE.</summary>
internal sealed class DirectPixelOverlay
{
    internal const string Denoiser = "diffusion_models/minimax_h3_ref2va_pruned_bf16.safetensors";
    private const string Pixel = "dwd_pixel_refiner.";
    private static readonly string[] Projections = ["attn.out_proj", "mlp.fc1", "mlp.fc2"];
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly HashSet<string> _replaced = new(StringComparer.Ordinal);
    internal int Layers { get; }
    internal int DecoderDepth { get; }

    internal static bool Matches(IReadOnlyDictionary<string, WeightSlice> source) =>
        source.ContainsKey("dwd_norm_out.linear.weight") && source.ContainsKey(Pixel + "feature_expand.weight");

    internal DirectPixelOverlay(byte[] directory, IReadOnlyDictionary<string, WeightSlice> source)
    {
        if (source.Count > 65536) throw Invalid();
        var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
        using var root = JsonDocument.Parse(directory, options);
        var metadata = root.RootElement.GetProperty("__metadata__");
        string Field(string key) => metadata.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 4096 } field
                ? field : throw Invalid();
        // Compare with a known component contract. Never resolve a URL, relative
        // path or repository supplied by untrusted checkpoint attributes.
        if (Field("pih3_perfected_base") != Denoiser["diffusion_models/".Length..] ||
            Field("dwd_perfected_export_mode") != "mixed_fp16_dwd" ||
            !int.TryParse(Field("dwd_perfected_quantized_layers"), NumberStyles.None,
                CultureInfo.InvariantCulture, out int quantized) || quantized < 3 || quantized % 3 != 0 ||
            !JsonElement.DeepEquals(JsonElement.Parse(Field("policy_config"), options),
                JsonElement.Parse("""{"image":{"mode":"grid","type":"DX"},"audio":{"mode":"grid","type":"DX"}}""")))
            throw Invalid();

        Layers = source.Keys.Count(k => k.StartsWith("blocks.", StringComparison.Ordinal) &&
            k.EndsWith(".adaln_proj.linear.weight", StringComparison.Ordinal));
        DecoderDepth = source.Keys.Count(k => k.StartsWith(Pixel + "blocks.", StringComparison.Ordinal) &&
            k.EndsWith(".attn.to_qkv.weight", StringComparison.Ordinal));
        int lowRank = Layers - quantized / Projections.Length;
        if (Layers is < 2 or > 1024 || lowRank <= 0 || DecoderDepth is < 1 or > 128 ||
            ProjectionCalibration.Packed(source, null, PackedVideoState.IsProjection) != ProjectionEncoding.Int8)
            throw Invalid();
        for (int i = 0; i < Layers; ++i)
        {
            string stem = FormattableString.Invariant($"blocks.{i}.");
            Replace(stem + "adaln_proj.linear.weight");
            Replace(stem + "adaln_proj.linear.bias");
            foreach (string op in Projections)
            {
                string name = stem + op;
                if (i < lowRank)
                {
                    foreach (string factor in new[] { ".lora_A.weight", ".lora_B.weight" })
                        _names.Add(name + factor, LowRankProjection.Component + "." + name + factor);
                }
                else
                {
                    Replace(name + ".weight");
                    if (source.GetValueOrDefault(name + ".weight")?.DType != "I8") throw Invalid();
                    foreach (string side in new[] { ".weight_scale", ".comfy_quant" })
                        _names.Add(name + side, PackedVideoState.Translate(name + side));
                }
            }
        }
        foreach (string key in new[] { "adaln_proj.linear.weight", "adaln_proj.linear.bias", "norm.weight",
                     "video_out.weight", "video_out.bias" }) Replace("final_layer." + key);
        foreach (string suffix in new[] { ".weight", ".bias" })
            _names.Add("dwd_norm_out.linear" + suffix, "transformer.dwd_norm_out.linear" + suffix);

        AddPixel("register_tokens", "register_tokens");
        foreach (string name in new[] { "feature_expand", "norm_out", "proj_out", "first_frame_proj_out" })
            Linear(name, name);
        for (int i = 0; i < DecoderDepth; ++i)
        {
            string stem = FormattableString.Invariant($"blocks.{i}.");
            string layer = FormattableString.Invariant($"transformer_blocks.{i}.");
            foreach (string norm in new[] { "norm1.weight", "norm2.weight", "scale1", "scale2" })
                AddPixel(stem + norm, layer + norm);
            Linear(stem + "attn.to_qkv", layer + "attn.qkv_proj");
            Linear(stem + "attn.to_out", layer + "attn.to_out.0");
            Linear(stem + "ff.w1", layer + "ff.net.0.proj");
            Linear(stem + "ff.w2", layer + "ff.net.2");
        }
        if (_names.Count != source.Count || source.Keys.Any(k => !_names.ContainsKey(k))) throw Invalid();

        void Replace(string key)
        {
            _replaced.Add(key);
            _names.Add(key, PackedVideoState.Translate(key));
        }
        void AddPixel(string key, string target) => _names.Add(Pixel + key, "vae.decoder." + target);
        void Linear(string key, string target)
        {
            AddPixel(key + ".weight", target + ".weight");
            AddPixel(key + ".bias", target + ".bias");
        }
    }

    internal ComponentCheckpoint Delta() => new("transformer",
        new ComponentState("", key => _names.TryGetValue(key, out var name) ? name : throw Invalid()));

    internal ComponentCheckpoint Basis(IReadOnlyDictionary<string, WeightSlice> source,
        IReadOnlyDictionary<string, WeightSlice> changes)
    {
        if (!PackedVideoState.Matches(source.ContainsKey) || !source.ContainsKey("adaln_t_table")) throw Invalid();
        foreach (string key in _replaced)
            if (!source.TryGetValue(key, out var original) ||
                !original.Dimensions.AsSpan().SequenceEqual(changes[key].Dimensions)) throw Invalid();
        return new("transformer", new ComponentState("", key =>
            _replaced.Contains(key) ? "unused." + key : PackedVideoState.Translate(key)));
    }

    private static InvalidDataException Invalid() =>
        new("The direct pixel decoder requires a matching pruned denoiser and a complete mixed projection layout.");
}
