using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Mask transitions to non-text decoders only when a media job requests a text answer.</summary>
internal static class MediaTextScores
{
    internal static bool Apply(Tensor logits, HybridTextGeometry? model, bool mediaToText, int firstToken = 0)
    {
        if (!mediaToText || model is not { Feedback: null }) return false;
        long length = logits.size(-1);
        if (firstToken < 0 || firstToken + length > model.Vocabulary)
            throw new InvalidDataException("Invalid output mode vocabulary.");
        int masked = 0;
        Suppress(model.AudioStartToken);
        if (model.AudioStartToken != model.MixedStartToken) Suppress(model.MixedStartToken);
        return masked == length;

        void Suppress(int? marker)
        {
            if (marker is not { } id) return;
            if ((uint)id >= model.Vocabulary) throw new InvalidDataException("Invalid output mode marker.");
            if (id < firstToken || id >= firstToken + length) return;
            using var column = logits.narrow(-1, id - firstToken, 1);
            column.fill_(float.NegativeInfinity);
            ++masked;
        }
    }
}
