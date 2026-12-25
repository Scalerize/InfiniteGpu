using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using TokenRules = InfiniteGPU.Compute.Speech.GenerationSettings;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TokenRules? Generation { get; init; }

    private sealed record ConditionalDescription(int DecoderLayers, int DecoderFfnDim, int DecoderAttentionHeads,
        int MaxTargetPositions, bool ScaleEmbedding, int DecoderStartTokenId, int EosTokenId = 2,
        double LayerNormEps = 1e-5, string ActivationFunction = "gelu");

    /// <summary>Bind the decoder only after the tensor schema has verified both attention stacks.
    /// No repository, model type, fixed vocabulary or language token is inferred from filenames.</summary>
    internal static DecoderConfig? FromCrossAttention(JsonElement config, PipelineNetwork model,
        IReadOnlyCollection<WeightSlice> tensors)
    {
        if (model.PackedRows != null) return null;
        var speech = model.SpeechEncoder;
        bool text = model.Family == PipelineFamily.Sequence && model.SequenceClassifier == null;
        if (!text && speech is not { Decoder: true, Vocabulary: > 0 }) return null;
        var positions = text && config.TryGetProperty("sequence_positions", out var learned)
            ? learned.Deserialize<SequencePositions>(ConfigJson) : null;
        if (text && positions == null) return null;
        var description = config.Deserialize<ConditionalDescription>(ConfigJson) ??
            throw new InvalidDataException(TensorProgram.Incomplete);
        var names = tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        string prefixRoot = positions?.Prefix ?? speech!.Prefix;
        string root = prefixRoot + "decoder.";
        string tokens = names.ContainsKey(root + "embed_tokens.weight")
            ? root + "embed_tokens.weight" : prefixRoot + "shared.weight";
        if (text && names.TryGetValue(root + "block.0." + RelativeDecoderProjection.Table, out var relative))
            return FromRelative(config, model, names, root, tokens, relative);
        int vocabulary = text ? config.GetProperty("decoder_vocab_size").GetInt32() : speech!.Vocabulary;
        int capacity = description.MaxTargetPositions > 0 ? description.MaxTargetPositions : model.Positions;
        string head = names.ContainsKey("proj_out.weight") ? "proj_out.weight" :
            names.ContainsKey("lm_head.weight") ? "lm_head.weight" : tokens;
        bool embedding = names.ContainsKey(root + "layernorm_embedding.weight");
        bool norm = names.ContainsKey(root + "layer_norm.weight");
        bool bias = names.ContainsKey("final_logits_bias");
        // Preserve the local decoder for unusual outer bias layouts that cannot share
        // the cooperative projection. Internal bias presence is per role and per layer.
        if (embedding != names.ContainsKey(root + "layernorm_embedding.bias") ||
            norm != names.ContainsKey(root + "layer_norm.bias") ||
            bias && !names["final_logits_bias"].Dimensions.AsSpan().SequenceEqual([1L, vocabulary])) return null;
        int layers = description.DecoderLayers;
        if (layers < 1 || layers > tensors.Count / CrossAttentionGeometry.Projections.Length)
            throw new InvalidDataException(TensorProgram.Incomplete);
        var biases = new char[layers];
        for (int layer = 0; layer < layers; layer++)
        {
            string path = FormattableString.Invariant($"{root}layers.{layer}.");
            int index = 0;
            foreach (string role in CrossAttentionGeometry.Projections)
            {
                if (names.ContainsKey(path + role + ".bias")) biases[layer] |= (char)(1 << index);
                index++;
            }
        }
        var generation = config.Deserialize<TokenRules>(ConfigJson) ?? new();
        generation = generation with { DecoderStartTokenId = generation.DecoderStartTokenId ?? description.DecoderStartTokenId };
        if (text) generation = new TokenRules().WithTextDefaults(generation);
        var prefix = generation.SpeechPrefix(description.DecoderStartTokenId, vocabulary, capacity, null);
        var cross = new CrossAttentionGeometry(root, tokens, head, model.Positions, model.Blocks - 1, prefix.Length,
            description.ScaleEmbedding, positions?.NormalizeBefore ?? true, embedding, norm, new string(biases), bias,
            positions?.PositionOffset ?? 0) { VariableRows = text, Sinusoidal = positions?.Sinusoidal == true }
                .WithPrefix(prefix, generation.RequiredHistory(capacity));
        var result = new DecoderConfig
        {
            ModelType = CrossAttentionGeometry.Implementation, NumHiddenLayers = layers,
            HiddenSize = model.Width, VocabSize = vocabulary, NumAttentionHeads = description.DecoderAttentionHeads,
            IntermediateSize = description.DecoderFfnDim, MaxPositionEmbeddings = capacity,
            RmsNormEps = description.LayerNormEps,
            HiddenAct = description.ActivationFunction == "swish" ? "silu" : description.ActivationFunction,
            TieWordEmbeddings = tokens == head, EosTokenId = JsonSerializer.SerializeToElement(description.EosTokenId),
            AttentionBias = true, MlpBias = true, CrossAttention = cross, Generation = generation
        };
        return result.BindWeights(names);
    }

    private DecoderConfig WithCrossGeneration(ReadOnlySpan<byte> json)
    {
        var baseline = Generation!;
        var data = JsonSerializer.Deserialize<TokenRules>(json, ConfigJson) ??
            throw new InvalidDataException("Missing conditional decoder token metadata.");
        var rules = CrossAttention!.VariableRows ? data.WithTextDefaults(baseline) : data.WithRolesFrom(baseline) with
        {
            DecoderStartTokenId = data.DecoderStartTokenId ?? baseline.DecoderStartTokenId,
            NoRepeatNgramSize = data.NoRepeatNgramSize ?? baseline.NoRepeatNgramSize
        };
        var prefix = rules.SpeechPrefix(0, VocabSize, MaxPositionEmbeddings, null);
        var result = this with { Generation = rules,
            CrossAttention = CrossAttention!.WithPrefix(prefix, rules.RequiredHistory(MaxPositionEmbeddings)) };
        result.Validate();
        return result;
    }

    private void ValidateConditional()
    {
        if (Generation is not { DecoderStartTokenId: not null } generation ||
            HiddenAct is not ("gelu" or "gelu_new" or "relu" or "silu" or "gelu_pytorch_tanh" or "gelu_fast") ||
            NumAttentionHeads < 1 || CrossAttention?.Relative == null && HiddenSize % NumAttentionHeads != 0 ||
            Storage is not { IsGguf: false, Packing: null } || Gated != null || ProjectionStorage != null ||
            RopeInterleaved || generation.NoRepeatNgramSize < 0 || generation.NoTimestampsTokenId < 0 ||
            generation.BeginSuppressTokens?.Any(id => (uint)id >= (uint)VocabSize) == true ||
            generation.SuppressTokens?.Any(id => (uint)id >= (uint)VocabSize) == true ||
            generation.BadWordsIds?.Any(ids => ids is not { Length: > 0 } ||
                ids.Any(id => (uint)id >= (uint)VocabSize)) == true ||
            CrossAttention != CrossAttention!.WithPrefix(generation.SpeechPrefix(0, VocabSize, MaxPositionEmbeddings, null),
                generation.RequiredHistory(MaxPositionEmbeddings)))
            throw new InvalidDataException("Invalid conditional decoder weights or token roles.");
        var shape = Shape;
        shape.Validate();
        Storage.Validate(shape);
        CollectEndTokens(EosTokenId, null);
    }
}
