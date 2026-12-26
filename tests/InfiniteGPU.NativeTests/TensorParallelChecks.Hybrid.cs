using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static partial class TensorParallelChecks
{
    private static async Task VerifyHybridAsync(DecoderConfig model, Workload job)
    {
        const string prefix = "model.language_model.";
        foreach (var (heads, bias, norm, tied, stream, storage) in new[]
        {
            (6, true, true, false, false, ProjectionStorage.Float),
            (6, false, false, true, true, ProjectionStorage.Float),
            (1, true, true, false, true, ProjectionStorage.Float),
            (2, true, false, true, false, ProjectionStorage.Float),
            (6, true, true, false, true, ProjectionStorage.MxFp8),
            (6, false, false, false, false, ProjectionStorage.NvFp4WithInput)
        })
        {
            // Deliberately use a convolution with more channels than the attention projection.
            int keys = Math.Min(3, heads);
            var geometry = new HybridGeometry(model.HiddenSize, model.IntermediateSize, heads, keys, 32,
                model.MaxPositionEmbeddings, "csf", 4, 5, 1e-5, 10000, 5000, .75, .5,
                bias, norm, bias, false, 1) { ChannelsLast = stream };
            static char Code(ProjectionStorage type) => (char)('A' + (int)type);
            var layers = Enumerable.Range(0, geometry.Layers).SelectMany(i =>
                WeightLayout.HybridBlock(geometry, prefix + $"layers.{i}.", i));
            var codes = Code(ProjectionStorage.Float) + string.Concat(layers.Select(t =>
                Code(t.Dimensions.Length == 2 ? storage : ProjectionStorage.Float))) +
                new string(Code(ProjectionStorage.Float), tied ? 1 : 2);
            var text = new HybridTextGeometry(geometry, prefix, prefix + (tied ? "embed_tokens.weight" : "lm_head.weight"),
                model.VocabSize, codes) { AudioStartToken = 16, MixedStartToken = 17 };
            var config = model with
            {
                ModelType = HybridTextGeometry.Implementation, NumHiddenLayers = geometry.Layers,
                NumAttentionHeads = heads, NumKeyValueHeads = keys, HeadDim = geometry.HeadWidth,
                AttentionBias = false, MlpBias = false, TieWordEmbeddings = tied,
                SlidingWindow = geometry.Window, RmsNormEps = geometry.Epsilon,
                RopeTheta = geometry.Theta, Hybrid = text
            };
            await VerifyModelAsync(config, job with
            {
                StreamWeights = stream, ReturnToEmbedding = tied, AttentionPageTokens = stream ? 2 : 0,
                WeightBytes = heads == 2 ? 2 : 4
            }, splitVocabulary: true);
            using var scope = NewDisposeScope();
            var row = ones(4);
            if (MediaTextScores.Apply(row, text, true, 15) ||
                !row.data<float>().ToArray().SequenceEqual([1, float.NegativeInfinity, float.NegativeInfinity, 1]) ||
                !MediaTextScores.Apply(ones(2), text, true, 16))
                throw new InvalidDataException("A local vocabulary interval produced an invalid media transition.");
        }
    }
}
