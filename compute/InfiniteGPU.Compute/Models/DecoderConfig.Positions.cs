using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    // Do not reparse one pair of JSON arrays per layer or placement trial.
    private sealed record PositionRules(RotaryScaling? Scaling);
    private static readonly ConditionalWeakTable<DecoderConfig, PositionRules> Rules = new();

    public int? OriginalMaxPositionEmbeddings { get; init; }
    public double PartialRotaryFactor { get; init; } = 1;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? StoredRotaryAmplitude { get; init; }

    private RotaryScaling? Scaling()
    {
        if (StoredRotaryAmplitude is { } amplitude)
        {
            if (RopeParameters != null || RopeScaling != null || OriginalMaxPositionEmbeddings is not int original || original < 2)
                throw new InvalidDataException("Inconsistent stored rotary factors.");
            return new("longrope", (double)MaxPositionEmbeddings / original, original, AttentionScale: amplitude) { Stored = true };
        }
        if (RopeParameters == null && RopeScaling == null) return null;
        return Rules.GetValue(this, static model => new(RotaryScaling.Read(model.RopeParameters ?? model.RopeScaling,
            model.MaxPositionEmbeddings, model.OriginalMaxPositionEmbeddings.GetValueOrDefault(), model.Latent != null))).Scaling;
    }

    private int? RotationWidth()
    {
        if (Delta != null || Hybrid != null || Gated != null) return null;
        double fraction = RopeParameters is { ValueKind: JsonValueKind.Object } rope &&
            rope.TryGetProperty("partial_rotary_factor", out var value) ? value.GetDouble() : PartialRotaryFactor;
        if (fraction == 1) return null;
        if (!double.IsFinite(fraction) || fraction <= 0 || fraction > 1 || NumAttentionHeads <= 0)
            throw new InvalidDataException("Invalid rotary fraction.");
        return checked((int)((HeadDim ?? HiddenSize / NumAttentionHeads) * fraction));
    }
}
