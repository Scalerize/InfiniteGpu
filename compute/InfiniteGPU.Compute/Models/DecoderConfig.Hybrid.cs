using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    public HybridTextGeometry? Hybrid { get; init; }

    public static DecoderConfig FromHybrid(JsonElement config, IReadOnlyCollection<WeightSlice> tensors) =>
        TryFromHybrid(config, tensors) ?? throw new NotSupportedException(TensorProgram.Incomplete);

    /// <summary>Bind the text tower by its embedding, operator norms and projection keys, independently of repository names.</summary>
    public static DecoderConfig? TryFromHybrid(JsonElement config, IReadOnlyCollection<WeightSlice> tensors)
    {
        if (config.ValueKind != JsonValueKind.Object) return null;
        var text = config.TryGetProperty("text_config", out var nested) ? nested : config;
        if (text.ValueKind != JsonValueKind.Object ||
            !text.TryGetProperty("layer_types", out _) && !text.TryGetProperty("full_attn_idxs", out _)) return null;
        const string tokens = "embed_tokens.weight";
        var names = tensors.Where(t => t.Name.EndsWith(tokens, StringComparison.Ordinal))
            .Select(t => t.Name[..^tokens.Length]).ToArray();
        if (names.Length == 0) return null;
        var map = tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        string? prefix = null;
        foreach (var candidate in names)
        {
            if (!map.ContainsKey(candidate + "embedding_norm.weight") ||
                !map.ContainsKey(candidate + "layers.0.operator_norm.weight")) continue;
            if (prefix != null) throw new NotSupportedException("Ambiguous hybrid text tower.");
            prefix = candidate;
        }
        if (prefix == null) return null;
        if (text.TryGetProperty("hidden_act", out var activation) && activation.ValueKind != JsonValueKind.Null &&
            activation.GetString() != "silu") throw new NotSupportedException(TensorProgram.Unknown);

        var geometry = WeightLayout.ResolveHybridOperators(
            HybridGeometry.Read(text, availableTensors: tensors.Count), prefix, map.ContainsKey);
        int convolution = geometry.Operators.IndexOf('c');
        if (convolution >= 0 && map.TryGetValue(prefix + $"layers.{convolution}.conv.conv.weight", out var filter) &&
            filter.Dimensions is [_, > 1, 1]) geometry = geometry with { ChannelsLast = true };
        if (geometry.Axial || map.ContainsKey(prefix + $"layers.{geometry.Layers}.operator_norm.weight"))
            throw new NotSupportedException(TensorProgram.Incomplete);
        var embedding = map[prefix + tokens];
        string? head = map.ContainsKey(WeightLayout.Output) ? WeightLayout.Output :
            map.ContainsKey(prefix + WeightLayout.Output) ? prefix + WeightLayout.Output : null;
        bool tied = text.TryGetProperty("tie_word_embeddings", out var tie) && tie.ValueKind != JsonValueKind.Null
            ? tie.GetBoolean() : head == null;
        if (tied) head = embedding.Name;
        if (head == null || embedding.Dimensions is not [> 1 and <= int.MaxValue, > 0] ||
            map.ContainsKey(head[..^6] + "bias")) throw new NotSupportedException(TensorProgram.Incomplete);
        int vocabulary = (int)embedding.Dimensions[0];
        if (text.TryGetProperty("vocab_size", out var count) && count.GetInt32() != vocabulary)
            throw new NotSupportedException(TensorProgram.Incomplete);

        var tower = new HybridTextGeometry(geometry, prefix, head, vocabulary, "");
        tower = tower with
        {
            Storage = HybridTextLayout.Inspect(tower, tensors),
            AudioStartToken = tower.Token(config, "audio_start_token_id"),
            MixedStartToken = tower.Token(config, "mixed_start_token_id")
        };
        var result = new DecoderConfig
        {
            ModelType = HybridTextGeometry.Implementation,
            NumHiddenLayers = geometry.Layers, HiddenSize = geometry.Width, IntermediateSize = geometry.Expansion,
            NumAttentionHeads = geometry.Heads, NumKeyValueHeads = geometry.KeyValueHeads, HeadDim = geometry.HeadWidth,
            MaxPositionEmbeddings = geometry.Positions, VocabSize = vocabulary, TieWordEmbeddings = tied,
            Dtype = embedding.DType switch { "BF16" => "bfloat16", "F16" => "float16", _ => "float32" },
            SlidingWindow = geometry.Window, RmsNormEps = geometry.Epsilon, RopeTheta = geometry.Theta,
            EosTokenId = text.TryGetProperty("eos_token_id", out var end) && end.ValueKind != JsonValueKind.Null
                ? end.Clone() : null,
            Hybrid = tower
        };
        result.Validate();
        return result;
    }

    private void ValidateHybrid()
    {
        if (ModelType != HybridTextGeometry.Implementation || Gated != null || ProjectionStorage != null ||
            Storage != null || Delta != null || Absolute != null || RopeInterleaved || HiddenAct != "silu" ||
            RopeScaling != null || RopeParameters != null || LayerTypes != null || HeadDim == null ||
            NumKeyValueHeads == null || UseSlidingWindow || MaxWindowLayers != null || SlidingWindow != Hybrid?.Geometry.Window)
            throw new InvalidDataException(TensorProgram.Incomplete);
        Shape.Validate();
        CollectEndTokens(EosTokenId, null);
    }
}
