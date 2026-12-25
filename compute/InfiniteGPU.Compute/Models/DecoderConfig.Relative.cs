using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using TokenRules = InfiniteGPU.Compute.Speech.GenerationSettings;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    private sealed record RelativeDescription(int NumDecoderLayers, int NumHeads, int DecoderVocabSize,
        [property: JsonPropertyName("d_kv")] int HeadWidth, [property: JsonPropertyName("d_ff")] int Expansion,
        int RelativeAttentionNumBuckets, int DecoderStartTokenId, int EosTokenId, bool ScalableAttention,
        int RelativeAttentionMaxDistance = 128, int? MaxTargetPositions = null, bool TieWordEmbeddings = true,
        double LayerNormEpsilon = 1e-6, string FeedForwardProj = "relu");

    private static DecoderConfig FromRelative(JsonElement config, PipelineNetwork model,
        Dictionary<string, WeightSlice> names, string root, string tokens, WeightSlice bias)
    {
        var spec = config.Deserialize<RelativeDescription>(ConfigJson)
            ?? throw new InvalidDataException(TensorProgram.Incomplete);
        string head = names.ContainsKey("lm_head.weight") ? "lm_head.weight" : tokens;
        bool gated = names.ContainsKey(root + "block.0.layer.2.DenseReluDense.wi_0.weight");
        long elements = checked((long)spec.RelativeAttentionNumBuckets * spec.NumHeads);
        int capacity = spec.MaxTargetPositions ?? int.MaxValue;
        var defaults = config.Deserialize<TokenRules>(ConfigJson) ?? throw new InvalidDataException(TensorProgram.Incomplete);
        var generation = new TokenRules().WithTextDefaults(defaults);
        var prefix = generation.SpeechPrefix(spec.DecoderStartTokenId, spec.DecoderVocabSize, capacity, null);
        var cross = new CrossAttentionGeometry(root, tokens, head, model.Positions, model.Blocks - 1, 1,
            false, true, false, true, "", false)
        {
            VariableRows = true,
            Relative = new(spec.RelativeAttentionNumBuckets, spec.RelativeAttentionMaxDistance, spec.TieWordEmbeddings,
                gated, spec.ScalableAttention, checked((int)(bias.Length / elements)))
        };
        var result = new DecoderConfig
        {
            ModelType = CrossAttentionGeometry.Implementation, NumHiddenLayers = spec.NumDecoderLayers,
            HiddenSize = model.Width, VocabSize = spec.DecoderVocabSize, NumAttentionHeads = spec.NumHeads,
            HeadDim = spec.HeadWidth, IntermediateSize = spec.Expansion, MaxPositionEmbeddings = capacity,
            RmsNormEps = spec.LayerNormEpsilon, HiddenAct = RelativeDecoderProjection.Activation(spec.FeedForwardProj),
            TieWordEmbeddings = tokens == head, EosTokenId = JsonSerializer.SerializeToElement(spec.EosTokenId),
            CrossAttention = cross.WithPrefix(prefix, generation.RequiredHistory(capacity)), Generation = generation
        };
        return result.BindWeights(names);
    }
}
