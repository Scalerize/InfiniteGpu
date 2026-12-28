using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Component contracts shared between inspection and offline execution.</summary>
public sealed record JointAttentionSettings
{
    [JsonPropertyName("_class_name")] public string Model { get; init; } = "CogVideoXTransformer3DModel";
    public int NumAttentionHeads { get; init; } = 30;
    public int AttentionHeadDim { get; init; } = 64;
    public int InChannels { get; init; } = 16;
    public int? OutChannels { get; init; } = 16;
    public bool FlipSinToCos { get; init; } = true;
    public int FreqShift { get; init; }
    public int TimeEmbedDim { get; init; } = 512;
    public int? OfsEmbedDim { get; init; }
    public int TextEmbedDim { get; init; } = 4096;
    public int NumLayers { get; init; } = 30;
    public bool AttentionBias { get; init; } = true;
    public int SampleWidth { get; init; } = 90;
    public int SampleHeight { get; init; } = 60;
    public int PatchSize { get; init; } = 2;
    public int? PatchSizeT { get; init; }
    public int TemporalCompressionRatio { get; init; } = 4;
    public int MaxTextSeqLength { get; init; } = 226;
    public string ActivationFn { get; init; } = "gelu-approximate";
    public string TimestepActivationFn { get; init; } = "silu";
    public bool NormElementwiseAffine { get; init; } = true;
    public double NormEps { get; init; } = 1e-5;
    public bool UseRotaryPositionalEmbeddings { get; init; }
    public bool UseLearnedPositionalEmbeddings { get; init; }
    public bool PatchBias { get; init; } = true;

    internal void Validate(DenoisingStack path, JointVideo layout)
    {
        if (Model != "CogVideoXTransformer3DModel" || AttentionHeadDim != layout.HeadWidth ||
            (long)NumAttentionHeads * AttentionHeadDim != path.Channels || NumLayers != path.Layers ||
            InChannels != layout.LatentChannels || OutChannels != InChannels || PatchSize != layout.Patch ||
            TimeEmbedDim != path.TimeWidth || TextEmbedDim != path.TextWidth || MaxTextSeqLength < 1 ||
            TemporalCompressionRatio != JointVideo.TemporalScale || SampleHeight < PatchSize || SampleWidth < PatchSize ||
            FreqShift >= path.Channels / 2 || FreqShift < 0 || !double.IsFinite(NormEps) || NormEps <= 0 ||
            !AttentionBias || !PatchBias || !NormElementwiseAffine || !UseRotaryPositionalEmbeddings ||
            UseLearnedPositionalEmbeddings || OfsEmbedDim != null || PatchSizeT != null ||
            ActivationFn != "gelu-approximate" || TimestepActivationFn != "silu")
            throw new NotSupportedException("The joint attention dimensions or embedding operators are incompatible.");
    }
}

public sealed record SpatialDecoderSettings
{
    [JsonPropertyName("_class_name")] public string Model { get; init; } = "AutoencoderKLCogVideoX";
    public int[] BlockOutChannels { get; init; } = [128, 256, 256, 512];
    public string[]? UpBlockTypes { get; init; }
    public int OutChannels { get; init; } = 3;
    public int LatentChannels { get; init; } = 16;
    public int LayersPerBlock { get; init; } = 3;
    public string ActFn { get; init; } = "silu";
    public int NormNumGroups { get; init; } = 32;
    public double TemporalCompressionRatio { get; init; } = 4;
    public double ScalingFactor { get; init; } = 1.15258426;
    public double? ShiftFactor { get; init; }
    public float[]? LatentsMean { get; init; }
    public float[]? LatentsStd { get; init; }
    public bool UsePostQuantConv { get; init; }
    public bool InvertScaleLatents { get; init; }

    internal void Validate(JointVideo layout)
    {
        if (Model != "AutoencoderKLCogVideoX" || OutChannels != 3 || LatentChannels != layout.LatentChannels ||
            BlockOutChannels == null || !BlockOutChannels.Reverse().SequenceEqual(layout.Widths) ||
            UpBlockTypes != null && (UpBlockTypes.Length != layout.Widths.Length ||
                UpBlockTypes.Any(t => t != "CogVideoXUpBlock3D")) ||
            NormNumGroups <= 0 || layout.Widths.Any(w => w % NormNumGroups != 0) || ActFn != "silu" ||
            LayersPerBlock != layout.Residuals - 1 || TemporalCompressionRatio != JointVideo.TemporalScale ||
            !double.IsFinite(ScalingFactor) || ScalingFactor <= 0 || ShiftFactor != null ||
            LatentsMean != null || LatentsStd != null || UsePostQuantConv || InvertScaleLatents)
            throw new NotSupportedException("The causal spatial decoder does not match the video latent geometry.");
    }
}

public sealed record VideoDdimSettings
{
    [JsonPropertyName("_class_name")] public string Model { get; init; } = "CogVideoXDDIMScheduler";
    public int NumTrainTimesteps { get; init; } = 1000;
    public double BetaStart { get; init; } = 0.00085;
    public double BetaEnd { get; init; } = 0.012;
    public string BetaSchedule { get; init; } = "scaled_linear";
    public double[]? TrainedBetas { get; init; }
    public bool SetAlphaToOne { get; init; } = true;
    public string PredictionType { get; init; } = "epsilon";
    public string TimestepSpacing { get; init; } = "leading";
    public bool RescaleBetasZeroSnr { get; init; }
    public double SnrShiftScale { get; init; } = 3;

    public void Validate()
    {
        if (Model != "CogVideoXDDIMScheduler" || BetaSchedule != "scaled_linear" || TrainedBetas != null ||
            NumTrainTimesteps is < 2 or > 1_000_000 || TimestepSpacing != "trailing" ||
            PredictionType != "v_prediction" || !double.IsFinite(SnrShiftScale) || SnrShiftScale <= 0 ||
            !(BetaStart > 0 && BetaStart <= BetaEnd && BetaEnd < 1))
            throw new NotSupportedException("The selected video DDIM schedule requires a different prediction operator.");
    }
}
