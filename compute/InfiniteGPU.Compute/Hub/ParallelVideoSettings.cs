using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed record ParallelVideoSettings(int NumLayers, int NumRefinerLayers, int InChannels, int OutChannels,
    int TextEmbedDim, int NumAttentionHeads, int AttentionHeadDim, int[] PatchSize, double MlpRatio,
    double ContextMlpRatio, double RefinerMlpRatio, int[] RopeAxesDim, double RopeTheta, double RopeTemporalScale,
    int PddSteps)
{
    [JsonPropertyName("_class_name")] public string? Kind { get; init; }

    internal void Validate(DenoisingStack path, ParallelVideo plan)
    {
        if (Kind != "PAN2Transformer3DModel" || NumLayers != path.Layers || NumRefinerLayers != plan.Refiners ||
            InChannels != 2L * OutChannels + 1 || OutChannels != path.Decoder!.Latent ||
            TextEmbedDim != path.TextWidth || AttentionHeadDim != plan.HeadWidth ||
            (long)NumAttentionHeads * AttentionHeadDim != path.Channels ||
            PatchSize is not [1, var h, var w] || h != plan.PatchHeight || w != plan.PatchWidth ||
            Math.Truncate(path.Channels * MlpRatio) != path.Expansion ||
            Math.Truncate(path.Channels * ContextMlpRatio) != plan.ContextExpansion ||
            Math.Truncate(path.Channels * RefinerMlpRatio) != plan.RefinementWidth ||
            RopeAxesDim is not [_, _, _] || RopeAxesDim.Any(d => d < 2 || d % 2 != 0) ||
            RopeAxesDim.Sum(x => (long)x) != AttentionHeadDim || !(RopeTheta > 0 && RopeTheta <= float.MaxValue) ||
            !(RopeTemporalScale > 0 && RopeTemporalScale <= float.MaxValue) || PddSteps != plan.Steps)
            throw new NotSupportedException("The joint denoiser and its rotary, patch or prediction heads disagree.");
    }
}

/// <summary>The trained partition is part of the export. An arbitrary step count
/// or guidance scale changes the meaning of its output projections.</summary>
public sealed record ParallelSchedule(string Schema, string ModelType, string TransformerComponent,
    string Conditioning, int PddSteps, int[] PddStepIndices, double GridMaxT, double VideoSchedulerShift,
    int NumInferenceSteps, int TransformerForwards, double GuidanceScale, string PrecisionDecoding,
    string AttentionBackend, string VsaVariant, double VsaSparsity, bool VsaCompressTextKeys, int VsaTileSize,
    string[] VsaTilePolicy)
{
    public void Validate(int heads)
    {
        if (Schema != "pan2-pdd-inference-contract-v1" || ModelType != "pan2" ||
            TransformerComponent != "transformer" || Conditioning != "first_latent_frame" ||
            PddSteps != heads || PddSteps is < 2 or > 1024 || PddStepIndices is not [0, .., var last] ||
            last != heads || NumInferenceSteps != PddStepIndices.Length - 1 || TransformerForwards != NumInferenceSteps ||
            GridMaxT != 0.999 || !(VideoSchedulerShift > 0 && VideoSchedulerShift <= float.MaxValue) ||
            GuidanceScale != 1 || PrecisionDecoding != "float32" || AttentionBackend != "VIDEO_SPARSE_ATTN_H3" ||
            VsaVariant != "vsa2" || !(VsaSparsity >= 0 && VsaSparsity <= 1) || !VsaCompressTextKeys ||
            VsaTileSize != ParallelVideo.TileLength || VsaTilePolicy is not ["first" or "last", "last", "last"])
            throw new NotSupportedException("Unsupported sparse attention or parallel sampling contract.");
        for (int i = 1; i < PddStepIndices.Length; i++)
            if (PddStepIndices[i] <= PddStepIndices[i - 1])
                throw new NotSupportedException("The prediction intervals must be strictly increasing.");
    }
}
