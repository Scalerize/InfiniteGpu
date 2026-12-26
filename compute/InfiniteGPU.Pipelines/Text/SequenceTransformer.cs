using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Language.Transformer;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

internal sealed record SequenceConfiguration
{
    public required string ModelType { get; init; }
    [JsonPropertyName("d_model")] public int Width { get; init; }
    public int EncoderLayers { get; init; }
    public int DecoderLayers { get; init; }
    public int EncoderAttentionHeads { get; init; }
    public int? EncoderFfnDim { get; init; }
    public int DecoderAttentionHeads { get; init; }
    public int? DecoderFfnDim { get; init; }
    public int MaxPositionEmbeddings { get; init; } = 1024;
    public int MaxSourcePositions { get; init; }
    public int MaxTargetPositions { get; init; }
    public int NumMelBins { get; init; } = 80;
    public int VocabSize { get; init; }
    public int? DecoderVocabSize { get; init; }
    public int DecoderStartTokenId { get; init; }
    public int? ForcedBosTokenId { get; init; }
    public int? NoRepeatNgramSize { get; init; }
    public int[][]? BadWordsIds { get; init; }
    public int EosTokenId { get; init; } = 2;
    public int PadTokenId { get; init; } = 1;
    public bool ScaleEmbedding { get; init; }
    public string ActivationFunction { get; init; } = "gelu";
    public double LayerNormEps { get; init; } = 1e-5;
    public SequenceClassifierGeometry? SequenceClassifier { get; init; }
    public SequencePositions? SequencePositions { get; init; }
    public SpeechEncoderGeometry? SpeechEncoder { get; init; }
    [JsonPropertyName("id2label")] public Dictionary<int, string>? Labels { get; init; }
    public string? ProblemType { get; init; }
    [JsonIgnore] public string Prefix { get; init; } = "model.";
    [JsonIgnore] public string OutputPrefix { get; init; } = "";
    [JsonIgnore] public bool? NormalizeBefore { get; init; }
    [JsonIgnore] public int? PositionOffset { get; init; }
    public bool PreNorm => NormalizeBefore ?? SequenceClassifier?.NormalizeBefore ?? SequencePositions?.NormalizeBefore ??
        (SpeechEncoder != null || ModelType is "whisper" or "mbart" or "pegasus");
    public int PositionStart => PositionOffset ?? SequenceClassifier?.PositionOffset ?? SequencePositions?.PositionOffset ??
        (ModelType is "bart" or "mbart" ? 2 : 0);
    public int Capacity => MaxTargetPositions > 0 ? MaxTargetPositions : MaxPositionEmbeddings;
}

internal sealed class SequenceTransformer(StageContext stage, SequenceConfiguration config) : IPairedSequenceModel
{
    public int Layers => config.EncoderLayers;
    public int Positions => config.MaxPositionEmbeddings;
    public int Eos => config.EosTokenId;
    public int Width => config.Width;
    public Tensor Embed(long[] ids) => Embed(ids, true, 0);
    private ConditionalPrediction? _generation;
    private readonly ModelWeights _weights = stage.Weights;
    private readonly SequenceBlock _block = new(config.PreNorm, config.LayerNormEps, config.ActivationFunction);
    private readonly string _root = config.SequenceClassifier?.Prefix ?? config.SequencePositions?.Prefix ?? config.Prefix;

    public Tensor Encode(Tensor x) => Encode(x, 1);

    internal Tensor Encode(Tensor x, int firstBlock, Action<int, Tensor>? beforeLayer = null, int tile = int.MaxValue)
    {
        using var scope = NewDisposeScope();
        var hidden = x.alias();
        for (int i = 0; i < config.EncoderLayers; i++)
        {
            if (!stage.Runs(i + firstBlock)) continue;
            stage.Cancellation.ThrowIfCancellationRequested();
            using var layer = NewDisposeScope();
            beforeLayer?.Invoke(i, hidden);
            string path = $"{_root}encoder.layers.{i}.";
            var y = Attention(hidden, path, i, 0, null, null, tile: tile);
            var next = Neural.TransformRows(y, tile, stage.Cancellation, (part, _) => FeedForward(part, path));
            hidden.Dispose();
            hidden = next.MoveToOuterDisposeScope();
        }
        bool normalize = stage.Runs(firstBlock + config.EncoderLayers - 1);
        if (normalize && _weights.Has(_root + "encoder.layer_norm.weight"))
            hidden = _weights.Norm(hidden, _root + "encoder.layer_norm", config.LayerNormEps);
        return hidden.MoveToOuterDisposeScope();
    }

    private Tensor Attention(Tensor x, string path, int layer, int offset, Tensor? encoded, DecoderMemory? cache,
        bool decoder = false, int tile = int.MaxValue, int partialHeads = 0)
    {
        using var scope = NewDisposeScope();
        string prefix = path + (encoded is null ? "self_attn" : "encoder_attn");
        string norm = prefix + "_layer_norm";
        var input = _block.Input(_weights, x, norm);
        Tensor q, keys, values;
        if (encoded is null)
        {
            (q, keys, values) = _weights.Triple(input, prefix + ".q_proj", prefix + ".k_proj", prefix + ".v_proj");
            if (cache != null) (keys, values) = cache.Append(layer, offset, keys, values);
        }
        else
        {
            q = _weights.Linear(input, prefix + ".q_proj");
            (keys, values) = cache == null ? _weights.Pair(encoded, prefix + ".k_proj", prefix + ".v_proj") :
                cache.Static(layer, () => _weights.Linear(encoded, prefix + ".k_proj"), () => _weights.Linear(encoded, prefix + ".v_proj"));
        }
        var y = decoder && partialHeads == 0
            ? Neural.Attention(q, keys, values, config.DecoderAttentionHeads, causal: encoded is null && q.size(1) > 1)
            : decoder && encoded is null ? Neural.CausalRows(q, keys, values, partialHeads, tile, stage.Cancellation)
            : Neural.AttentionRows(q, keys, values, partialHeads == 0 ? config.EncoderAttentionHeads : partialHeads,
                tile, stage.Cancellation);
        var output = _weights.Linear(y, prefix + ".out_proj");
        return (partialHeads == 0 ? _block.Residual(_weights, x, output, norm) : output).MoveToOuterDisposeScope();
    }

    private Tensor FeedForward(Tensor x, string path) => _block.FeedForward(_weights, x, path);

    public PipelineReply RunSection()
    {
        bool decoder = config.SequenceClassifier != null && stage.Start > Layers;
        var section = stage.Section!;
        var part = section.Operator(decoder);
        bool cross = section.Second(decoder);
        int layer = stage.Start - 1 - (decoder ? Layers : 0);
        string path = $"{_root}{(decoder ? "decoder" : "encoder")}.layers.{layer}.";
        string norm = path + (!part.Attention ? "final_layer_norm" : cross ? "encoder_attn_layer_norm" : "self_attn_layer_norm");
        bool audio = config.ModelType == "whisper";
        int positions = audio ? config.MaxSourcePositions : Math.Min(Positions, stage.Limits.MaxEmbeddingTokens);
        int expansion = (decoder ? config.DecoderFfnDim : config.EncoderFfnDim) ?? checked(Width * 4);
        if (config.SequenceClassifier != null)
            return SequenceClassification.Section(stage, Layers, config.DecoderLayers, Width, positions,
                decoder ? config.DecoderAttentionHeads : config.EncoderAttentionHeads, expansion, Project, Merge);
        bool weighted = audio && stage.Task == "audio-classification" && config.SpeechEncoder?.Weighted == true;
        using var mix = weighted && part.Attention && part.Starts ? _weights["layer_weights"].softmax(0) : null;
        return TensorSectionRunner.Run(stage, Layers, Width, positions, config.EncoderAttentionHeads, expansion,
            x => Project(x, null), Merge, weighted ? [ActivationLimit.Floats(3, positions, Width)] : null, audio ? Validate : null);

        Tensor Project(Tensor x, Tensor? encoded) => part.Attention
            ? Attention(x, path, layer, 0, encoded, null, decoder, stage.Limits.PrefillChunkTokens, part.Count)
            : _block.Project(_weights, x, path);

        Tensor Merge(Tensor x, Tensor update)
        {
            var next = _block.Residual(_weights, x, update, norm);
            return !part.Attention && stage.Start == Layers && _weights.Has(_root + "encoder.layer_norm.weight")
                ? _weights.Norm(next, _root + "encoder.layer_norm", config.LayerNormEps) : next;
        }

        void Validate(Tensor[] frame)
        {
            if (frame[0].size(1) != positions || weighted && !frame[1].shape.AsSpan().SequenceEqual(frame[0].shape))
                throw new InvalidDataException("Invalid speech encoder state.");
            if (mix is not null) frame[1].add_(frame[0] * mix[layer]);
        }
    }

    internal Tensor Tokens(long[] ids, bool encoder)
    {
        string prefix = _root + (encoder ? "encoder." : "decoder.");
        var vocabulary = _weights.Has(prefix + "embed_tokens.weight") ? prefix + "embed_tokens" : _root + "shared";
        var x = _weights.Lookup(vocabulary, ids).unsqueeze(0);
        if (config.ScaleEmbedding) x.mul_(Math.Sqrt(config.Width));
        return x;
    }

    public Tensor Embed(long[] ids, bool encoder, int offset)
    {
        using var scope = NewDisposeScope();
        return Position(Tokens(ids, encoder), encoder, offset).MoveToOuterDisposeScope();
    }

    internal Tensor Position(Tensor input, bool encoder, int offset)
    {
        string prefix = _root + (encoder ? "encoder." : "decoder.");
        var x = config.SequencePositions?.Sinusoidal == true ? SinusoidalPositions.Add(input, offset) :
            _weights.AddPositions(input, prefix + "embed_positions.weight", checked(offset + config.PositionStart));
        if (_weights.Has(prefix + "layernorm_embedding.weight")) x = _weights.Norm(x, prefix + "layernorm_embedding", config.LayerNormEps);
        return x;
    }

    public Tensor Decoder(Tensor input, Tensor encoded, int offset, DecoderMemory? cache)
    {
        using var scope = NewDisposeScope();
        var hidden = input.alias();
        for (int i = 0; i < config.DecoderLayers; i++)
        {
            if (cache == null && !stage.Runs(1 + config.EncoderLayers + i)) continue;
            stage.Cancellation.ThrowIfCancellationRequested();
            using var layer = NewDisposeScope();
            string path = $"{_root}decoder.layers.{i}.";
            var y = Attention(hidden, path, i, offset, null, cache, decoder: true);
            y = Attention(y, path, i, offset, encoded, cache, decoder: true);
            var next = FeedForward(y, path);
            hidden.Dispose();
            hidden = next.MoveToOuterDisposeScope();
        }
        return hidden.MoveToOuterDisposeScope();
    }

    public Tensor NormalizeDecoder(Tensor hidden) => _weights.Has(_root + "decoder.layer_norm.weight")
        ? _weights.Norm(hidden, _root + "decoder.layer_norm", config.LayerNormEps)
        : hidden;

    private Tensor Decode(long token, int offset, Tensor encoded, DecoderMemory cache)
    {
        using var scope = NewDisposeScope();
        var hidden = NormalizeDecoder(Decoder(Embed([token], false, offset), encoded, offset, cache));
        var root = config.OutputPrefix;
        var output = _weights.Has(root + "proj_out.weight") ? root + "proj_out" :
            _weights.Has(root + "lm_head.weight") ? root + "lm_head" :
            _weights.Has(_root + "decoder.embed_tokens.weight") ? _root + "decoder.embed_tokens" : _root + "shared";
        var logits = _weights.Project(hidden, output, null);
        if (_weights.Optional(root + "final_logits_bias") is { } bias) logits.add_(bias);
        return logits.flatten().MoveToOuterDisposeScope();
    }

    public long[] Generate(Tensor encoded, int limit)
    {
        if (_generation == null)
        {
            // Embedded language towers carry their configuration under text_config.
            var embedded = config.SequencePositions != null ? null : new GenerationSettings
            {
                DecoderStartTokenId = config.DecoderStartTokenId, ForcedBosTokenId = config.ForcedBosTokenId,
                NoRepeatNgramSize = config.NoRepeatNgramSize, BadWordsIds = config.BadWordsIds
            };
            _generation = ConditionalPrediction.Read(stage, config.DecoderVocabSize ?? config.VocabSize, config.Capacity, embedded);
        }
        return _generation.Run(encoded, Decode, config.DecoderLayers, config.Capacity, Eos, limit, stage.Cancellation);
    }

    internal long[] Generate(Tensor encoded, GenerationSettings settings, int limit, IReadOnlyList<int?> prompt)
    {
        var prediction = new ConditionalPrediction(settings with
        {
            BadWordsIds = settings.BadWordsIds ?? config.BadWordsIds,
            NoRepeatNgramSize = settings.NoRepeatNgramSize ?? config.NoRepeatNgramSize
        }, prompt);
        return prediction.Run(encoded, Decode, config.DecoderLayers, config.Capacity, Eos, limit, stage.Cancellation);
    }
}
