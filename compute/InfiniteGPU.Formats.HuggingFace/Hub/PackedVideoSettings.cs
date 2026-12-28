using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed record PackedSchedule(float VideoShift, float AudioShift)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DirectPixels { get; init; }

    public static PackedSchedule Direct { get; } = new(12, 6) { DirectPixels = true };

    internal static PackedSchedule From(JsonElement video, JsonElement audio) => new(Shift(video), Shift(audio));

    private static float Shift(JsonElement description)
    {
        var clock = ComponentCheckpoint.Read<Clock>(description);
        if (clock.Kind != "MiniMaxH3Scheduler" || !(clock.Shift > 0 && clock.Shift <= float.MaxValue) ||
            clock.StochasticSampling || clock.EulerUpdateForm is not (null or "blend"))
            throw new NotSupportedException("The selected video schedule requires a different integrator.");
        return clock.Shift;
    }

    private sealed record Clock([property: JsonPropertyName("_class_name")] string Kind, float Shift,
        bool StochasticSampling, string? EulerUpdateForm);
}

internal sealed record PackedTransformerSettings(
    [property: JsonPropertyName("_class_name")] string Kind,
    int NumAttentionHeads, int AttentionHeadDim, int HiddenSize, int NumLayers, int NumRefinerLayers, int FfnDim,
    int InChannels, int AudioInChannels, int[] PatchSize, int TextDim, int FreqDim, int TimeEmbedHiddenDim,
    int TimeEmbedDim, int RopeFreqDim, double RopeTheta, double NormEps, double QkNormEps, double FinalNormEps)
{
    internal PackedGeometry Geometry(int text)
    {
        if (Kind != "MiniMaxH3Transformer3DModel" || PatchSize is not [1, PackedGeometry.Patch, PackedGeometry.Patch] ||
            TextDim != text || RopeFreqDim != AttentionHeadDim / 8 || RopeTheta != 10000 ||
            NormEps != PackedGeometry.Epsilon || QkNormEps != NormEps || FinalNormEps != NormEps)
            throw new NotSupportedException("Unsupported packed attention, position or patch contract.");
        return new(InChannels, AudioInChannels, HiddenSize, FfnDim, NumLayers, NumRefinerLayers, NumAttentionHeads,
            AttentionHeadDim, FreqDim, TimeEmbedHiddenDim, TimeEmbedDim);
    }
}

public sealed record PatchDecoderSettings(
    [property: JsonPropertyName("_class_name")] string Kind,
    int OutChannels, int LatentChannels, int[] SpatialDownsampleFactors, int[] TemporalDownsampleFactors,
    int DecoderNumLayers, int DecoderNumAttentionHeads, int DecoderAttentionHeadDim, int DecoderNumRegisterTokens,
    int DecoderFfnMult, double DecoderRopeTheta, double DecoderRopeDimRatio, double DecoderNormEps,
    int ClipLength, int TokenDrop, float[] LatentsMean, float[] LatentsStd)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DirectPixels { get; init; }

    public PatchDecoder Geometry(int channels)
    {
        if (Kind != "AutoencoderKLMiniMaxH3" || OutChannels != 3 || channels != LatentChannels ||
            Product(SpatialDownsampleFactors) != PatchDecoder.Spatial ||
            Product(TemporalDownsampleFactors) != PatchDecoder.Temporal ||
            ClipLength != PatchDecoder.Clip || TokenDrop != PatchDecoder.PerClip - PatchDecoder.Overlap ||
            DecoderRopeTheta != 100 || DecoderRopeDimRatio != 0.75 || DecoderNormEps != PackedGeometry.Epsilon ||
            DecoderAttentionHeadDim < 8 || DecoderAttentionHeadDim % 8 != 0 ||
            LatentsMean == null || LatentsStd == null || LatentsMean.Length != channels || LatentsStd.Length != channels ||
            LatentsMean.Any(x => !float.IsFinite(x)) || LatentsStd.Any(x => !float.IsFinite(x) || x <= 0))
            throw new NotSupportedException("Incompatible decoder window, channels, position encoding or normalization.");
        int width = checked(DecoderNumAttentionHeads * DecoderAttentionHeadDim);
        return new(DecoderNumLayers, width, DecoderNumAttentionHeads, checked(width * DecoderFfnMult), DecoderNumRegisterTokens)
            { DirectPixels = DirectPixels };

        static int Product(int[]? factors)
        {
            if (factors is not { Length: > 0 and <= 16 } || factors.Any(x => x is not (1 or 2)))
                throw new NotSupportedException("Invalid compression factors.");
            return factors.Aggregate(1, (a, b) => a * b);
        }
    }
}
