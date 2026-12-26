using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Session-local state. The global bank is owned by SequenceState.
/// Only selections for the current chunk survive a return to the loop entry.</summary>
internal sealed class LatentState : IDisposable
{
    private readonly LatentAttentionGeometry _shape;
    private readonly LayerRange _layers;
    private readonly int _first, _length, _visits;
    private readonly LayerCache[] _windows;
    private readonly KeySelection?[] _selections;
    private Tensor? _residual, _gate;
    private int _rows;

    internal int Cycle { get; private set; }
    internal KeySelection? Selection { get; set; }
    internal int[]? Positions { get; private set; }
    internal bool SkipProjection { get; private set; }

    internal LatentState(TransformerShape model, LayerRange layers, int context, AttentionHistory? history)
    {
        (_shape, _layers) = (model.Latent!, layers);
        var loop = _shape.Loop;
        _length = loop?.Overlap(layers) ?? 0;
        _first = Math.Max(layers.Start, loop?.Start ?? 0);
        _visits = loop?.Visits(layers) ?? 1;
        _selections = new KeySelection?[_length];
        _windows = new LayerCache[checked(_length * ((loop?.Cycles ?? 1) - 1))];
        for (int i = 0; i < _windows.Length; i++)
            _windows[i] = new(model, context, loop!.Window, history?.Reserve(loop.Window));
    }

    internal void Begin(DecoderRequest request, int count, int[]? positions)
    {
        if (request.Op == DecoderOp.Revisit)
        {
            if (Cycle == 0 || count != _rows) throw new InvalidDataException("Unexpected repeat or chunk length.");
            return;
        }
        if (Cycle != 0) throw new InvalidDataException("The preceding decoder pass has not finished.");
        _rows = count;
        Positions = positions;
        SkipProjection = request.SkipProjection;
        if (_shape.Shared(_layers.Start))
            Selection = KeySelection.Receive(request.Position, count, _shape.Index!, request.LookupRows);
        else if (request.LookupRows != null) throw new InvalidDataException("Unexpected attention selections.");
    }

    internal void Save(int layer)
    {
        if ((uint)(layer - _first) < _length) _selections[layer - _first] = Selection;
    }

    internal KeySelection? Selected(int layer) => Cycle == 0 ? Selection : _selections[layer - _first];
    internal LayerCache? Window(int layer) => Cycle == 0 ? null : _windows[(Cycle - 1) * _length + layer - _first];

    internal void Enter(int cycle, Tensor hidden, StageWeights? leader, CancellationToken ct)
    {
        Cycle = cycle;
        if (leader == null) return;
        string key = _shape.Loop!.Gate(cycle);
        using var scope = NewDisposeScope();
        double epsilon = hidden.dtype == ScalarType.BFloat16 ? 1.0 / 128 : 1.0 / 8388608;
        var normalized = DecoderBlock.Normalize(hidden, null, epsilon);
        _gate = leader.Projection(key + "weight").Project(normalized, leader[key + "bias"], ct, null, null)
            .sigmoid_().DetachFromDisposeScope();
        _residual = hidden.alias().DetachFromDisposeScope();
    }

    internal Tensor Blend(Tensor hidden)
    {
        using var scope = NewDisposeScope();
        var update = (hidden - _residual!).mul_(_gate!).add_(_residual!);
        _gate!.Dispose();
        _residual!.Dispose();
        _gate = _residual = null;
        return update.MoveToOuterDisposeScope();
    }

    internal void Finish()
    {
        Cycle = 0;
        Array.Clear(_selections);
        Positions = null;
    }

    internal int[]? Outgoing()
    {
        if (_layers.End >= _shape.Pattern.Length || !_shape.Shared(_layers.End)) return null;
        // An exit stage sends its selections with the suffix, never on a back edge.
        bool exit = _shape.Loop?.ContainsEnd(_layers) == true;
        return (_visits == 1 || Cycle == (exit ? 0 : 1)) ? Selection?.Indices : null;
    }

    internal Tensor Transform(Tensor input, RotaryTable rotation, LayerCache[] global, DecoderBlock[] blocks,
        StageWeights weights, int position, CancellationToken ct)
    {
        var hidden = input;
        if (_length == 0)
        {
            Run(_layers.Start, _layers.End);
            return hidden;
        }
        var loop = _shape.Loop!;
        bool entry = loop.ContainsStart(_layers), exit = loop.ContainsEnd(_layers);
        if (Cycle == 0) Run(_layers.Start, _first);
        else if (entry) BlendPass();
        while (Cycle < loop.Cycles)
        {
            if (entry) Enter(Cycle, hidden, weights, ct);
            Run(_first, _first + _length);
            Cycle++;
            if (!entry || !exit)
            {
                if (Cycle == _visits) Finish();
                return hidden;
            }
            BlendPass();
        }
        Finish();
        if (exit) Run(loop.End, _layers.End);
        return hidden;

        void Run(int start, int end)
        {
            for (int layer = start; layer < end; layer++)
            {
                ct.ThrowIfCancellationRequested();
                int i = layer - _layers.Start;
                var next = blocks[i].Forward(hidden, rotation, global[i], position, _rows, ct, latent: this);
                if (!ReferenceEquals(hidden, input)) hidden.Dispose();
                hidden = next;
            }
        }

        void BlendPass()
        {
            var update = Blend(hidden);
            if (!ReferenceEquals(hidden, input)) hidden.Dispose();
            hidden = update;
        }
    }

    public void Dispose()
    {
        _residual?.Dispose();
        _gate?.Dispose();
        foreach (var window in _windows) window.Dispose();
    }
}
