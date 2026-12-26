using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>One layer of one sequence. Sliding attention keeps at most one window of keys and values.</summary>
internal sealed class LayerCache(TransformerShape model, int context, int window = 0, AttentionPages? pages = null)
    : IDisposable
{
    internal AttentionPages? Pages { get; } = pages;
    private readonly int _capacity = window > 0 ? Math.Min(context, window) : context;
    private Tensor? _keys;
    private Tensor? _values;
    private int _oldest;
    private Tensor? _history;
    private Tensor? _state;
    private LexicalState? _lexical;
    internal LexicalState Lexical => _lexical ??= new();
    private KeyIndexHistory? _indexHistory;
    internal KeyIndexHistory IndexHistory => _indexHistory ??= new();
    internal int Context => context;

    public (Tensor History, Tensor State) Selective(Tensor input, SelectiveStateGeometry state)
    {
        _history ??= zeros(state.Kernel - 1, model.Expansion, input.dtype, input.device).DetachFromDisposeScope();
        _state ??= zeros(model.Expansion, state.States, ScalarType.Float32, input.device).DetachFromDisposeScope();
        return (_history, _state);
    }

    public (Tensor History, Tensor State) Recurrent(Tensor input, DeltaGeometry delta)
    {
        _history ??= zeros(delta.Kernel - 1, delta.ConvWidth, input.dtype, input.device).DetachFromDisposeScope();
        _state ??= zeros(delta.ValueHeads, delta.Channels, delta.Channels, ScalarType.Float32, input.device)
            .DetachFromDisposeScope();
        return (_history, _state);
    }

    public (Tensor Key, Tensor Value) Append(Tensor keys, Tensor values, int position, int count)
    {
        // With no possible successor the live projections already contain the entire context.
        if (position == 0 && count == context && model.Latent?.Loop == null || window == 1) return (keys, values);
        _keys ??= Allocate(keys);
        _values ??= Allocate(values);
        if (position <= _capacity - count)
        {
            _keys.narrow(1, position, count).copy_(keys);
            _values.narrow(1, position, count).copy_(values);
            return (_keys.narrow(1, 0, position + count), _values.narrow(1, 0, position + count));
        }

        // A single query sees the entire ring. Each key already has its absolute rotation.
        // Permuting (key, value) pairs together avoids moving a full window at every token.
        if (count == 1)
        {
            _keys.narrow(1, _oldest, 1).copy_(keys);
            _values.narrow(1, _oldest, 1).copy_(values);
            if (++_oldest == _capacity) _oldest = 0;
            return (_keys, _values);
        }

        // The causal mask for a chunk needs chronological order and at most window - 1 old rows.
        var k = Join(_keys, keys, position);
        var v = Join(_values, values, position);
        _oldest = 0;
        return (k, v);
    }

    private Tensor Allocate(Tensor source)
    {
        long[] shape = [model.KeyValueHeads, _capacity, model.HeadWidth];
        // Native CPU size classes can double a large allocation at the boundary of a power of two.
        var cache = source.is_cpu() ? CpuStorage.Empty(shape, source.dtype) : empty(shape, source.dtype, source.device);
        return cache.DetachFromDisposeScope();
    }

    internal (Tensor Keys, Tensor Values) Stored(int offset, int rows)
    {
        if (_keys is null || _values is null) throw new InvalidDataException("Missing first-pass attention history.");
        return (_keys.narrow(1, offset, rows), _values.narrow(1, offset, rows));
    }

    internal void StoreSource(Tensor keys, Tensor values, int position, int count, CancellationToken ct)
    {
        if (Pages != null)
        {
            Pages.Store(keys, values, position, count, ct);
            return;
        }
        _keys ??= Allocate(keys);
        _values ??= Allocate(values);
        _keys.narrow(1, position, count).copy_(keys);
        _values.narrow(1, position, count).copy_(values);
    }

    internal Tensor ReadSource(Tensor queries, int count, int rows, CancellationToken ct)
    {
        if (Pages != null) return Pages.Source(queries, model, count, rows, ct);
        if (_keys is null || _values is null) throw new InvalidDataException("Missing encoder memory.");
        using var scope = NewDisposeScope();
        var output = nn.functional.scaled_dot_product_attention(queries.unsqueeze(0),
            _keys.narrow(1, 0, rows).unsqueeze(0), _values.narrow(1, 0, rows).unsqueeze(0));
        return output.transpose(1, 2).reshape(count, model.QueryWidth).MoveToOuterDisposeScope();
    }

    private Tensor Join(Tensor buffer, Tensor next, int position)
    {
        Tensor rows;
        if (position < _capacity)
            rows = position == 0 ? next : cat([buffer.narrow(1, 0, position), next], 1);
        else if (_oldest == 0 || _oldest == _capacity - 1)
            rows = cat([buffer.narrow(1, _oldest == 0 ? 1 : 0, _capacity - 1), next], 1);
        else
            rows = cat([buffer.narrow(1, _oldest + 1, _capacity - _oldest - 1),
                buffer.narrow(1, 0, _oldest), next], 1);
        buffer.copy_(rows.narrow(1, rows.size(1) - _capacity, _capacity));
        return rows;
    }

    public void Dispose()
    {
        _keys?.Dispose();
        _values?.Dispose();
        _history?.Dispose();
        _state?.Dispose();
        _lexical?.Dispose();
        _indexHistory?.Dispose();
    }
}

internal sealed class SequenceState : IDisposable
{
    private readonly AttentionHistory? _history;
    private readonly AttentionHistory? _encoderHistory;
    private LexicalState? _lookupHistory;
    internal LexicalState LookupHistory => _lookupHistory ??= new();
    public int Length { get; set; }
    public LayerCache[] Cache { get; }
    internal LatentState? Latent { get; }
    public LayerCache[]? Encoder { get; }
    public int SourceRows { get; set; }
    public DecoderRestrictions? Restrictions { get; set; }
    public HybridState? Hybrid { get; }
    public RotaryGridMap? Coordinates { get; init; }
    public bool ExtendedContext { get; init; }
    internal TensorCursor? Cursor { get; }

    internal SequenceState(TransformerShape model, LayerRange layers, Workload job, string? scratchDirectory,
        AttentionWorkspace? workspace)
    {
        if (layers.Slice is { } slice) Cursor = new(slice.Index == 0, layers.Count,
            TensorCursor.FirstPart(slice.Heads != 0, model.StateSpace != null), model.Latent?.Loop);
        if (job.AttentionPageTokens != 0 && layers.Slice is not { Heads: 0 })
            _history = new AttentionHistory(model, job, layers, scratchDirectory ?? Path.GetTempPath(),
                workspace ?? throw new InvalidOperationException("Missing attention workspace."));
        int context = job.ContextTokens;
        if (model.CrossAttention is { } source && layers.Slice is not { Heads: 0 })
        {
            if (job.AttentionPageTokens != 0)
                _encoderHistory = new(model, job with { ContextTokens = source.SourceRows }, layers,
                    scratchDirectory ?? Path.GetTempPath(), workspace!);
            Encoder = new LayerCache[layers.Count];
            for (int i = 0; i < Encoder.Length; ++i)
                Encoder[i] = new(model, source.SourceRows, pages: _encoderHistory?.Reserve(0));
        }
        if (model.Hybrid is { } tower)
        {
            if (layers.Slice is not { Heads: 0 }) Hybrid = new(tower.Geometry, layers, context, _history);
            Cache = [];
            return;
        }
        if (model.Latent != null && layers.Slice is not { Heads: 0 }) Latent = new(model, layers, context, _history);
        Cache = new LayerCache[layers.Count];
        for (int i = 0; i < layers.Count; i++)
        {
            int layer = layers.Start + i, window = model.WindowFor(layer);
            var pages = model.Delta?.Recurrent(layer) == true ? null : _history?.Reserve(window);
            Cache[i] = new(model, context, window, pages);
        }
    }

    public void Dispose()
    {
        Cursor?.Dispose();
        _history?.Dispose();
        _encoderHistory?.Dispose();
        _lookupHistory?.Dispose();
        if (Encoder != null)
            foreach (var layer in Encoder) layer.Dispose();
        Hybrid?.Dispose();
        Latent?.Dispose();
        foreach (var layer in Cache) layer.Dispose();
    }
}
