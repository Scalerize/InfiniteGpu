using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Mask transitions to non-text decoders only when a media job requests a text answer.</summary>
internal static class MediaTextScores
{
    internal static void Apply(Tensor logits, HybridTextGeometry? model, bool mediaToText)
    {
        if (!mediaToText || model is not { Feedback: null }) return;
        Suppress(model.AudioStartToken);
        Suppress(model.MixedStartToken);

        void Suppress(int? marker)
        {
            if (marker is not { } id) return;
            if ((uint)id >= logits.size(-1)) throw new InvalidDataException("Invalid output mode marker.");
            using var column = logits.narrow(-1, id, 1);
            column.fill_(float.NegativeInfinity);
        }
    }
}
