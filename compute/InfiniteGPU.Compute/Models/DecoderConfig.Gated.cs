using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    public GatedTextGeometry? Gated { get; init; }
    public GatedStorage? ProjectionStorage { get; init; }

    /// <summary>A text-only lease on a multimodal checkpoint never asks for visual projections.</summary>
    public static DecoderConfig FromGated(GatedTextGeometry text, IReadOnlyCollection<WeightSlice> tensors)
    {
        text.Validate();
        var config = new DecoderConfig
        {
            ModelType = GatedDecoderGeometry.Implementation,
            NumHiddenLayers = text.NumHiddenLayers, HiddenSize = text.HiddenSize, IntermediateSize = text.IntermediateSize,
            NumAttentionHeads = text.NumAttentionHeads, NumKeyValueHeads = text.NumKeyValueHeads, HeadDim = text.HeadDim,
            MaxPositionEmbeddings = text.MaxPositionEmbeddings, VocabSize = text.VocabSize, Dtype = "float32",
            LayerTypes = text.LayerTypes, SlidingWindow = text.SlidingWindow, RmsNormEps = text.RmsNormEps,
            RopeTheta = text.Shape.Theta, EosTokenId = text.EosTokenId, Gated = text,
            ProjectionStorage = GatedStorage.Read(text, tensors)
        };
        config.Validate();
        return config;
    }

    private void ValidateGated()
    {
        if (ModelType != GatedDecoderGeometry.Implementation || Gated == null || ProjectionStorage == null ||
            Absolute != null || RopeInterleaved || HiddenAct != "silu" || RopeScaling != null || RopeParameters != null)
            throw new InvalidDataException("Invalid gated decoder configuration.");
        Gated.Validate();
        Shape.Validate();
        if (Shape with { Gated = null } != Gated.Shape) throw new InvalidDataException("Mismatched decoder geometry.");
        CollectEndTokens(EosTokenId, null);
    }
}
