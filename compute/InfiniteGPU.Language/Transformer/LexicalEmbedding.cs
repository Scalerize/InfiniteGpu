using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Inject a shared value gated by each stream's normalized query and lexical key,
/// then add a depthwise causal convolution at the n-gram stride.</summary>
internal sealed partial class LexicalEmbedding
{
    private readonly ICodebookWeights _weights;
    private readonly PerLayerEmbedding _geometry;
    private readonly int _hidden;
    private readonly int _streams;
    private readonly double _epsilon;
    private readonly NGramRows? _indices;
    private readonly Partition[] _tables;
    private readonly string _key;
    private readonly string _value;
    private readonly Tensor _normKey;
    private readonly Tensor _normQuery;
    private readonly Tensor _normConv;
    private readonly Tensor _kernel;

    internal LexicalEmbedding(ICodebookWeights weights, string prefix, PerLayerEmbedding geometry, int hidden,
        int streams, double epsilon, bool indexed = false)
    {
        _weights = weights;
        _geometry = geometry;
        _hidden = hidden;
        _streams = streams;
        _epsilon = epsilon;
        string layer = prefix + "ple.";
        _key = layer + "key_proj";
        _value = layer + "value_proj";
        _normKey = weights[layer + "norm_key.weight"];
        _normQuery = weights[layer + "norm_query.weight"];
        _normConv = weights[layer + "norm_conv.weight"];
        _kernel = weights[layer + "conv1d.weight"];
        _indices = indexed ? null : ReadIndex(weights, prefix, geometry);
        _tables = new Partition[geometry.Parts];
        for (int i = 0; i < _tables.Length; ++i)
        {
            string name = geometry.TableName(prefix, i);
            var reader = (weights as ILexicalTables)?.Table(name);
            if (reader != null && (reader.Rows != geometry.RowsPerPart || reader.Columns != geometry.RowWidth))
                throw new InvalidDataException("Invalid layer embedding dimensions.");
            _tables[i] = new(name, reader);
        }
    }

    internal static NGramRows ReadIndex(ICodebookWeights weights, string prefix, PerLayerEmbedding geometry)
    {
        string lookup = prefix + "ple.ple_embedding.";
        return new(geometry, Read("layer_multipliers"), Read("ngram_heads_offsets"), Read("ngram_heads_vocab_sizes"));

        ReadOnlySpan<long> Read(string key)
        {
            var data = weights[lookup + key];
            if (data.dtype != ScalarType.Int64 || !data.is_cpu() || !data.is_contiguous())
                throw new InvalidDataException("The n-gram index must be a contiguous I64 buffer.");
            return MemoryMarshal.Cast<byte, long>(data.bytes);
        }
    }

    internal Tensor Apply(Tensor state, ReadOnlySpan<int> tokens, LexicalState? cache, CancellationToken ct)
    {
        if (state.ndim != 2 || state.size(0) * (_indices == null ? _geometry.Heads : 1) != tokens.Length || tokens.Length == 0 ||
            state.size(1) != (long)_streams * _hidden)
            throw new InvalidDataException("The residual streams and lexical tokens disagree.");
        ct.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        var values = Gate(state, tokens, cache, ct);
        var normalized = ResidualMixer.Normalize(values, _normConv, _hidden, _epsilon);
        var convolution = Convolve(normalized, cache, ct);
        var result = (values + convolution).add_(state);
        if (_indices != null) cache?.Advance(tokens, _geometry);
        return result.MoveToOuterDisposeScope();
    }

    private Tensor Gate(Tensor state, ReadOnlySpan<int> tokens, LexicalState? cache, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var embeddings = Lookup(state, tokens, cache is null ? [] : cache.Tokens, ct);
        var (keys, values) = _weights.Pair(embeddings, _key, _value, ct);
        var key = ResidualMixer.Normalize(keys, _normKey, _hidden, _epsilon);
        var query = ResidualMixer.Normalize(state, _normQuery, _hidden, _epsilon);
        var scores = (key * query).view(state.size(0), _streams, _hidden).sum(-1, keepdim: true)
            .div_(Math.Sqrt(_hidden));
        var gate = (scores.sign() * scores.abs().clamp_min(1e-6).sqrt()).sigmoid();
        return (values.unsqueeze(1) * gate).flatten(1).MoveToOuterDisposeScope();
    }

    private Tensor Convolve(Tensor values, LexicalState? cache, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        var history = cache?.History(values, _geometry);
        if (history is not null && CausalConvolution.TryForward(values, _kernel.squeeze(1), null, history, ct,
                out var direct, _geometry.Order))
            return direct.silu_().MoveToOuterDisposeScope();

        int span = _geometry.History;
        var source = history is null || span == 0 ? values : cat([history, values], 0);
        var output = nn.functional.conv1d(source.t().unsqueeze(0), _kernel, null,
            padding: history is null ? span : 0, dilation: _geometry.Order, groups: _hidden * _streams);
        if (history is not null && span > 0) history.copy_(source.narrow(0, values.size(0), span));
        var rows = output.squeeze(0).narrow(1, 0, values.size(0)).t();
        return nn.functional.silu(rows).MoveToOuterDisposeScope();
    }
}
