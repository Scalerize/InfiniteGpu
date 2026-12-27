using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

internal sealed record T5Configuration
{
    [JsonPropertyName("d_model")] public int Width { get; init; }
    [JsonPropertyName("d_ff")] public int? Expansion { get; init; }
    [JsonPropertyName("n_positions")] public int? Positions { get; init; }
    public int? MaxPositionEmbeddings { get; init; }
    public int? MaxTargetPositions { get; init; }
    public int VocabSize { get; init; }
    public int? DecoderVocabSize { get; init; }
    public int NumLayers { get; init; }
    public bool ScalableAttention { get; init; }
    public int? NumDecoderLayers { get; init; }
    public int NumHeads { get; init; }
    public int RelativeAttentionNumBuckets { get; init; } = 32;
    public int RelativeAttentionMaxDistance { get; init; } = 128;
    public double LayerNormEpsilon { get; init; } = 1e-6;
    public string FeedForwardProj { get; init; } = "relu";
    public bool TieWordEmbeddings { get; init; } = true;
    public int EosTokenId { get; init; } = 1;
    public int? PadTokenId { get; init; }
    public int DecoderStartTokenId { get; init; }
    public SequenceClassifierGeometry? SequenceClassifier { get; init; }
    public SequencePositions? SequencePositions { get; init; }
}

internal sealed class T5Transformer(StageContext stage, T5Configuration config) : IPairedSequenceModel
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly string _root = config.SequenceClassifier?.Prefix ?? config.SequencePositions?.Prefix ?? "";
    public int Layers => config.NumLayers;
    public int Positions => config.MaxPositionEmbeddings ?? config.Positions ?? stage.Limits.MaxEmbeddingTokens;
    public int Eos => config.EosTokenId;
    public int Width => config.Width;

    private Tensor Normalize(Tensor x, string path) =>
        RelativeBlock.Normalize(x, _weights[path + ".weight"], config.LayerNormEpsilon);

    private string Embeddings(bool decoder)
    {
        string path = _root + (decoder ? "decoder.embed_tokens" : "encoder.embed_tokens");
        return _weights.Has(path + ".weight") ? path : _root + "shared";
    }

    public Tensor Embed(long[] ids) => Embed(ids, true, 0);
    public Tensor Embed(long[] ids, bool encoder, int offset) => _weights.Lookup(Embeddings(!encoder), ids).unsqueeze(0);

    private Func<long, long, Tensor> Bias(int length, bool decoder, int offset, int layer = 0, bool fullSequence = false)
    {
        string prefix = decoder ? "decoder" : "encoder";
        string name = $"{_root}{prefix}.block.{layer}.layer.0.SelfAttention.relative_attention_bias";
        if (decoder && !fullSequence)
        {
            var indices = RelativePositions.Indices(1, length, config.RelativeAttentionNumBuckets,
                config.RelativeAttentionMaxDistance, false, offset);
            var bias = _weights.Lookup(name, indices).t().unsqueeze(0).unsqueeze(2);
            return (_, _) => bias;
        }
        var distances = RelativePositions.Distances(_weights, name, length, config.RelativeAttentionNumBuckets,
            config.RelativeAttentionMaxDistance, !decoder);
        if (length > stage.Limits.PrefillChunkTokens) return Slice;
        var shared = Slice(0, length);
        return (_, _) => shared;

        Tensor Slice(long first, long rows)
        {
            var bias = RelativePositions.Rows(distances, first, rows);
            if (decoder) bias.add_(full(new[] { rows, length }, float.NegativeInfinity).triu(first + 1));
            return bias;
        }
    }

    private Tensor Attention(Tensor x, int layer, string path, Func<long, long, Tensor>? bias, DecoderMemory? cache = null,
        int position = 0, Tensor? encoder = null, int partialHeads = 0)
    {
        using var scope = NewDisposeScope();
        string prefix = path + (encoder is null ? "SelfAttention" : "EncDecAttention");
        var state = Normalize(x, path + "layer_norm");
        Tensor query, keys, values;
        if (encoder is null)
        {
            (query, keys, values) = _weights.Triple(state, prefix + ".q", prefix + ".k", prefix + ".v");
            if (cache != null) (keys, values) = cache.Append(layer, position, keys, values);
        }
        else
        {
            query = _weights.Linear(state, prefix + ".q");
            (keys, values) = cache == null ? _weights.Pair(encoder, prefix + ".k", prefix + ".v") :
                cache.Static(layer, () => _weights.Linear(encoder, prefix + ".k"), () => _weights.Linear(encoder, prefix + ".v"));
        }
        // T5 folds the attention scale into its trained query weights.
        int heads = partialHeads == 0 ? config.NumHeads : partialHeads;
        RelativeBlock.ScaleQuery(query, query.size(-1) / heads);
        var attention = Neural.AttentionRows(query, keys, values, heads,
            stage.Limits.PrefillChunkTokens, stage.Cancellation, bias);
        var output = _weights.Linear(attention, prefix + ".o");
        return (partialHeads == 0 ? x + output : output).MoveToOuterDisposeScope();
    }

    private Tensor FeedForward(Tensor x, string path) =>
        Neural.TransformRows(x, stage.Limits.PrefillChunkTokens, stage.Cancellation, (part, _) => part + Project(part, path));

    private Tensor Project(Tensor x, string path)
    {
        string prefix = path + "DenseReluDense.";
        var normalized = Normalize(x, path + "layer_norm");
        bool gated = _weights.Has(prefix + "wi_0.weight");
        return RelativeBlock.Project(_weights, normalized, prefix, gated,
            RelativeDecoderProjection.Activation(config.FeedForwardProj));
    }

    public PipelineReply RunSection()
    {
        var (contribution, merge) = Projections();
        int positions = Math.Min(Positions, stage.Limits.MaxEmbeddingTokens);
        int expansion = config.Expansion ?? checked(Width * 4);
        if (config.SequenceClassifier != null)
            return SequenceClassification.Section(stage, Layers, config.NumDecoderLayers ?? Layers, Width, positions,
                config.NumHeads, expansion, contribution, merge);
        return TensorSectionRunner.Run(stage, Layers, Width, positions, config.NumHeads, expansion,
            x => contribution(x, null), merge);
    }

    internal Tensor ApplySection(TensorSection part, Tensor hidden, Tensor? sum)
    {
        var (contribution, merge) = Projections();
        return TensorSectionRunner.Apply(stage, part, hidden, sum, x => contribution(x, null), merge);
    }

    private (Func<Tensor, Tensor?, Tensor>, Func<Tensor, Tensor, Tensor>) Projections()
    {
        bool decoder = config.SequenceClassifier != null && stage.Start > Layers;
        var section = stage.Section!;
        var part = section.Operator(decoder);
        bool cross = section.Second(decoder);
        int layer = stage.Start - 1 - (decoder ? Layers : 0);
        string prefix = $"{_root}{(decoder ? "decoder" : "encoder")}.block.{layer}.layer.";
        return (Contribution, Merge);

        Tensor Contribution(Tensor x, Tensor? encoded)
        {
            if (!part.Attention) return Project(x, prefix + (decoder ? "2." : "1."));
            var bias = cross ? null : Bias(checked((int)x.size(1)), decoder, 0,
                config.ScalableAttention ? layer : 0, fullSequence: decoder);
            return Attention(x, layer, prefix + (cross ? "1." : "0."), bias, encoder: encoded, partialHeads: part.Count);
        }

        Tensor Merge(Tensor x, Tensor update) => !part.Attention && stage.Start == Layers
            ? Normalize(x + update, _root + "encoder.final_layer_norm") : x + update;
    }

    public Tensor Encode(Tensor x)
    {
        int first = Math.Clamp(stage.Start - 1, 0, config.NumLayers);
        int end = Math.Clamp(stage.End - 1, first, config.NumLayers);
        return Encode(x, new(first, end - first), stage.Runs(config.NumLayers));
    }

    internal Tensor Encode(Tensor x, LayerRange layers, bool normalize)
    {
        if (layers.Count != 0) layers.Validate(config.NumLayers);
        using var scope = NewDisposeScope();
        var hidden = x.alias();
        var bias = config.ScalableAttention || layers.Count == 0
            ? null : Bias((int)x.size(1), false, 0);
        for (int layer = layers.Start; layer < layers.End; layer++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var block = NewDisposeScope();
            var prefix = $"{_root}encoder.block.{layer}.layer.";
            var attention = Attention(hidden, layer, prefix + "0.", bias ?? Bias((int)x.size(1), false, 0, layer));
            var next = FeedForward(attention, prefix + "1.");
            hidden.Dispose();
            hidden = next.MoveToOuterDisposeScope();
        }
        if (normalize)
            hidden = Normalize(hidden, _root + "encoder.final_layer_norm");
        return hidden.MoveToOuterDisposeScope();
    }

    public Tensor Decoder(Tensor input, Tensor encoded, int offset, DecoderMemory? cache)
    {
        using var scope = NewDisposeScope();
        int layers = config.NumDecoderLayers ?? config.NumLayers;
        var hidden = input.alias();
        int length = checked((int)input.size(1) + offset);
        var bias = config.ScalableAttention ? null : Bias(length, true, offset, fullSequence: cache == null);
        for (int layer = 0; layer < layers; layer++)
        {
            if (cache == null && !stage.Runs(1 + config.NumLayers + layer)) continue;
            stage.Cancellation.ThrowIfCancellationRequested();
            using var block = NewDisposeScope();
            var prefix = $"{_root}decoder.block.{layer}.layer.";
            var local = bias ?? Bias(length, true, offset, layer, cache == null);
            var attention = Attention(hidden, layer, prefix + "0.", local, cache, offset);
            var cross = Attention(attention, layer, prefix + "1.", null, cache, offset, encoded);
            var next = FeedForward(cross, prefix + "2.");
            hidden.Dispose();
            hidden = next.MoveToOuterDisposeScope();
        }
        return hidden.MoveToOuterDisposeScope();
    }

    public Tensor NormalizeDecoder(Tensor hidden) => Normalize(hidden, _root + "decoder.final_layer_norm");

    private ConditionalPrediction? _generation;

    public long[] Generate(Tensor encoded, int limit)
    {
        int capacity = config.MaxTargetPositions ?? int.MaxValue;
        _generation ??= ConditionalPrediction.Read(stage, config.DecoderVocabSize ?? config.VocabSize, capacity);
        int layers = config.NumDecoderLayers ?? config.NumLayers;
        string vocabulary = Embeddings(true);
        string projection = _weights.Has("lm_head.weight") ? "lm_head" : vocabulary;
        return _generation.Run(encoded, Predict, layers, capacity, Eos, limit, stage.Cancellation);

        Tensor Predict(long current, int position, Tensor source, DecoderMemory cache)
        {
            var token = _weights.Lookup(vocabulary, current).unsqueeze(0);
            var hidden = NormalizeDecoder(Decoder(token, source, position, cache));
            if (config.TieWordEmbeddings) hidden.mul_(1 / Math.Sqrt(config.Width));
            return _weights.Project(hidden, projection, null).flatten();
        }
    }
}
