using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>State belongs to a contiguous slice of layers. Local operators retain only their receptive field.</summary>
internal sealed class HybridState : IDisposable
{
    private readonly HybridGeometry _model;
    private readonly LayerRange _layers;
    private readonly int _context;
    private readonly LayerCache?[] _attention;
    private readonly History?[] _signals;

    internal int Length { get; private set; }

    internal HybridState(HybridGeometry model, LayerRange layers, int context, AttentionHistory? history = null)
    {
        layers.Validate(model.Layers);
        if (context < 1 || context > model.Positions || model.Axial)
            throw new ArgumentOutOfRangeException(nameof(context));
        _model = model;
        _layers = layers;
        _context = context;
        _attention = new LayerCache[layers.Count];
        _signals = new History[layers.Count];
        for (int i = 0; i < layers.Count; ++i)
        {
            switch (model.Operators[layers.Start + i])
            {
                case 'c':
                    _signals[i] = new(Math.Min(model.Kernel - 1, context));
                    break;
                case 's':
                case 'f':
                    int window = model.WindowFor(layers.Start + i);
                    _attention[i] = new(HybridStack.AttentionShape(model), context, window, history?.Reserve(window));
                    break;
            }
        }
    }

    internal void Validate(HybridGeometry model, LayerRange layers, int position, int count)
    {
        if (_model != model || _layers != layers || Length != position || count > _context - Length)
            throw new InvalidDataException("Mismatched hybrid sequence state.");
    }

    internal void Advance(int count) => Length = checked(Length + count);
    internal LayerCache? Attention(int layer) => _attention[layer - _layers.Start];
    internal Tensor Signal(int layer, Tensor x) => _signals[layer - _layers.Start]!.Append(x);

    public void Dispose()
    {
        foreach (var cache in _attention) cache?.Dispose();
        foreach (var cache in _signals) cache?.Dispose();
    }

    private sealed class History(int capacity) : IDisposable
    {
        private Tensor? _buffer;
        private long _valid;

        internal Tensor Append(Tensor input)
        {
            if (capacity == 0) return input;
            int axis = checked((int)input.ndim - 2);
            if (_buffer is null)
            {
                long[] shape = input.shape;
                shape[axis] = capacity;
                _buffer = empty(shape, input.dtype, input.device).DetachFromDisposeScope();
            }
            // Until the window fills, append directly into the unused suffix without copying the prefix.
            long rows = input.size(axis);
            if (rows <= capacity - _valid)
            {
                _buffer.narrow(axis, _valid, rows).copy_(input);
                _valid += rows;
                return _buffer.narrow(axis, 0, _valid);
            }
            var joined = _valid == 0 ? input : cat([_buffer.narrow(axis, 0, _valid), input], axis);
            long count = joined.size(axis);
            _valid = Math.Min(count, capacity);
            _buffer.narrow(axis, 0, _valid).copy_(joined.narrow(axis, count - _valid, _valid));
            return joined;
        }

        public void Dispose() => _buffer?.Dispose();
    }
}
