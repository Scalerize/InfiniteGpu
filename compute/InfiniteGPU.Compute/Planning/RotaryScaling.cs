using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Frequency rules stored by value so stage manifests can compare pinned configurations.</summary>
public sealed record RotaryScaling(string Kind, double Factor, int OriginalContext = 0, double Low = 1,
    double High = 4, double BetaSlow = 1, double BetaFast = 32, double AttentionScale = 1)
{
    public RotaryFactors? Factors { get; init; }

    // Latent attention uses separate amplitudes for rotary channels and
    // the complete query. Applying the latter before attention preserves
    // the native score normalization for both paged and resident KV caches.
    public double QueryScale { get; init; } = 1;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Stored { get; init; }
    [JsonIgnore] public bool Adaptive => Stored || Factors != null;

    internal static double Amplitude(int context, int boundary)
    {
        if (boundary < 2 || context < boundary)
            throw new InvalidDataException("Invalid original context for rotary factors.");
        return Math.Sqrt(1 + Math.Log((double)context / boundary) / Math.Log(boundary));
    }

    internal static RotaryScaling? Read(JsonElement? settings, int context = 0, int original = 0, bool latent = false)
    {
        if (settings is null) return null;
        var root = settings.Value;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid rotary parameters.");
        string? kind = root.TryGetProperty("rope_type", out var type) || root.TryGetProperty("type", out type)
            ? type.GetString() : "default";
        if (kind == "default") return null;
        if (kind is "longrope" or "su")
        {
            int boundary = checked((int)Read("original_max_position_embeddings", original));
            double amplitude = Read("attention_factor", Amplitude(context, boundary));
            double ratio = (double)context / boundary;
            var banded = new RotaryScaling("longrope", ratio, boundary, AttentionScale: amplitude)
                { Factors = RotaryFactors.Read(root) };
            banded.Validate();
            return banded;
        }
        if (kind is not ("linear" or "llama3" or "yarn"))
            throw new NotSupportedException("Unsupported rotary scaling method.");
        double Read(string name, double fallback) => root.TryGetProperty(name, out var item) &&
            item.ValueKind != JsonValueKind.Null ? item.GetDouble() : fallback;
        double factor = Read("factor", 1);
        double query = 1, amplitudeFactor = kind == "yarn" && factor > 1 ? 1 + 0.1 * Math.Log(factor) : 1;
        int boundaryLength = checked((int)Read("original_max_position_embeddings", latent ? original : 0));
        if (latent && kind == "yarn")
        {
            double rotary = Read("mscale", 1), all = Read("mscale_all_dim", 0);
            if (boundaryLength < 1 || !double.IsFinite(rotary) || !double.IsFinite(all) || rotary < 0 || all < 0)
                throw new InvalidDataException("Invalid latent YaRN scaling parameters.");
            double gain = 0.1 * Math.Log(factor);
            double common = 1 + gain * all;
            amplitudeFactor = (1 + gain * rotary) / common;
            query = common * common;
        }
        var scale = new RotaryScaling(kind, factor, boundaryLength,
            Read("low_freq_factor", 1), Read("high_freq_factor", 4), Read("beta_slow", 1), Read("beta_fast", 32),
            Read("attention_factor", amplitudeFactor)) { QueryScale = query };
        scale.Validate();
        return scale;
    }

    internal void Validate()
    {
        Factors?.Validate();
        if (Kind is not ("linear" or "llama3" or "yarn" or "longrope") ||
            (Kind == "longrope") != Adaptive || Stored && Factors != null || Adaptive && OriginalContext < 2 ||
            !double.IsFinite(Factor) || Factor < 1 ||
            !double.IsFinite(AttentionScale) || AttentionScale <= 0 ||
            !double.IsFinite(QueryScale) || QueryScale <= 0 || Kind != "yarn" && QueryScale != 1 ||
            Kind == "llama3" && (!double.IsFinite(Low) || !double.IsFinite(High) || Low <= 0 || High <= Low || OriginalContext < 1) ||
            Kind == "yarn" && (!double.IsFinite(BetaSlow) || !double.IsFinite(BetaFast) || BetaSlow <= 0 || BetaFast <= BetaSlow))
            throw new InvalidDataException("Invalid rotary scaling parameters.");
    }

    public double Frequency(TransformerShape shape, int index, double original, bool extended = false,
        RotaryFactors? stored = null)
    {
        if (Adaptive)
        {
            var bands = Factors ?? stored ?? throw new InvalidDataException("Missing stored rotary factors.");
            return original / (extended ? bands.Long : bands.Short)[index];
        }
        if (Kind == "linear") return original / Factor;
        if (Kind == "llama3")
        {
            double cycles = OriginalContext * original / Math.Tau;
            double blend = Math.Clamp((cycles - Low) / (High - Low), 0, 1);
            return original * (blend + (1 - blend) / Factor);
        }
        // YaRN interpolates only the lower frequencies. Retain the high-frequency end for local positions.
        double length = OriginalContext > 0 ? OriginalContext : shape.Context;
        double Dimension(double rotations) => shape.RotaryChannels * Math.Log(length / (Math.Tau * rotations)) /
            (2 * Math.Log(shape.Theta));
        double left = Math.Max(0, Math.Floor(Dimension(BetaFast)));
        double right = Math.Min(shape.RotaryChannels - 1, Math.Ceiling(Dimension(BetaSlow)));
        double mix = Math.Clamp((index - left) / Math.Max(0.001, right - left), 0, 1);
        return original * (1 - mix + mix / Factor);
    }
}
