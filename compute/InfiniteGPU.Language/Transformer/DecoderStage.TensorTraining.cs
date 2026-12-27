using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Transport;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

public sealed partial class DecoderStage
{
    // One tensor group is one logical pipeline stage. Its training frames execute serially.
    // The rank derives the layer and phase locally, and consumes each saved graph exactly once.
    private sealed class TensorPass(int count, int[]? lengths, DecoderOp initial) : IDisposable
    {
        internal readonly record struct Part(DecoderOp Backward, Frame Graph, int Layer)
        {
            internal Tensor Input => Graph.Input ?? Graph.Output;
        }

        internal readonly Stack<Part> Parts = [];
        internal readonly int Count = count;
        internal readonly int[]? Lengths = lengths?.ToArray();
        internal DecoderOp Next = initial;
        internal int Layer;
        private Tensor? _privateState;

        // A mixer has a second, private edge between the two projections. Preserve
        // its values or adjoints locally while the first columns are reduced remotely.
        internal Tensor SplitState(Tensor packed, int columns)
        {
            if (_privateState is not null) throw new InvalidOperationException("Unconsumed state projection.");
            _privateState = packed.narrow(1, columns, packed.size(1) - columns).detach().DetachFromDisposeScope();
            return packed.narrow(1, 0, columns);
        }

        internal Tensor JoinState(Tensor reduced)
        {
            using var state = _privateState ?? throw new InvalidOperationException("Missing local mixer state.");
            _privateState = null;
            return cat([reduced.to_type(state.dtype), state], 1);
        }

        internal void Save(Tensor input, Tensor output, DecoderOp backward, bool replay = false)
        {
            if (!output.requires_grad) throw new InvalidOperationException("Missing tensor gradient graph.");
            var frame = replay ? new Frame(null, input, Count) : new Frame(input, output, Count);
            Parts.Push(new(backward, frame, Layer));
            frame.Retain();
        }

        public void Dispose()
        {
            _privateState?.Dispose();
            while (Parts.TryPop(out var part)) part.Graph.Dispose();
        }
    }

    private TensorPass? _tensorPass;
    private int _gradientTile;
    private bool _readingGradient;

    private DecoderReply TrainPart(DecoderRequest request, CancellationToken ct)
    {
        if (_prepared || _training.HasValue && _training != request.Session || request.StepSize != 0 ||
            request.Checkpoint != null || request.SkipProjection || request.RotaryPositions != null ||
            request.LookupRows != null || request.ExtendedContext || request.Position < 0 ||
            (request.Op == DecoderOp.TensorTrainInput) != (request.Tokens != null))
            throw new InvalidDataException("Unexpected tensor training payload.");
        if (request.Op is DecoderOp.TensorReadGradient or DecoderOp.TensorWriteGradient)
            return ExchangeGradient(request);
        bool leader = Definition.First;
        var phases = TensorTraining.Phases.For(Definition.Config);
        var firstPart = phases.IncludesFirst(Definition.Layers.Slice!) ? phases.First : phases.Second;
        var expected = _tensorPass?.Next ?? (leader ? DecoderOp.TensorTrainInput : firstPart);
        if (request.Op != expected || request.Position != _completed || _readingGradient || _gradientTile != 0 ||
            _completed == int.MaxValue)
            throw new InvalidOperationException("Unexpected tensor training phase or microbatch.");
        int width = DecoderPayload.InputWidth(Definition.Config, request.Op);
        int count = request.Tokens?.Length ?? (request.Activations?.Length ?? 0) / width;
        if (count < 1 || count > Definition.Workload.ChunkTokens ||
            request.SequenceLengths is { } lengths && lengths.Sum() != count)
            throw new InvalidDataException("Unexpected tensor training dimensions.");
        _training = request.Session;
        var pass = _tensorPass ??= new TensorPass(count, request.SequenceLengths, expected);
        if (pass.Count != count || request.Op == phases.First &&
            !pass.Lengths.AsSpan().SequenceEqual(request.SequenceLengths))
            throw new InvalidDataException("Inconsistent tensor training segments.");
        ct.ThrowIfCancellationRequested();

        if (request.Op == DecoderOp.TensorTrainInput)
        {
            var embedded = LoadInput(request, out _, ct);
            if (_shape.Absolute != null) embedded = AddAbsolutePositions(embedded, 0, count, pass.Lengths, ct);
            pass.Next = firstPart;
            return new(_version, Export(embedded));
        }

        var rows = Import(request.Activations, count, width);
        if (request.Op is DecoderOp.TensorTrainStateStep or DecoderOp.TensorBackwardStateParameters)
            rows = pass.JoinState(rows);
        if (request.Op == DecoderOp.TensorTrainOutput)
        {
            rows.requires_grad_(true);
            var frame = new Frame(rows, FinalNorm(rows, ct), count);
            _frames.Add(_forwarded++, frame);
            frame.Retain();
            pass.Next = DecoderOp.Loss;
            return new(_version);
        }
        if (phases.Backward(request.Op) || request.Op == DecoderOp.TensorBackwardResidual)
        {
            var saved = pass.Parts.Pop();
            var graph = saved.Graph;
            using (graph)
            {
                if (saved.Backward != request.Op) throw new InvalidOperationException("Unexpected tensor derivative.");
                var output = graph.Input is null
                    ? ProjectPart(saved.Input, saved.Layer, request.Op == phases.BackwardFirst, pass, ct)
                    : graph.Output;
                output.backward([rows]);
                _weights.Gradient?.Check();
                ct.ThrowIfCancellationRequested();
                using var gradient = saved.Input.grad ?? throw new InvalidOperationException("Missing tensor derivative.");
                if (pass.Parts.TryPeek(out var part)) pass.Next = part.Backward;
                else
                {
                    _completed++;
                    _tensorPass = null;
                }
                return new(_version, Export(request.Op == DecoderOp.TensorBackwardStateStep
                    ? pass.SplitState(gradient, _shape.StateSpace!.Projected) : gradient));
            }
        }

        int layer = pass.Layer;
        if (request.Op == DecoderOp.TensorTrainResidual)
        {
            var saved = pass.Parts.Peek();
            bool attention = saved.Backward == phases.BackwardFirst;
            bool normalized = TensorCalls.NormalizedResidual(_shape);
            if (normalized) rows.requires_grad_(true);
            var joined = _stateBlocks != null ? rows.add_(pass.Parts.ElementAt(1).Input.detach())
                : MergeResidual(rows, saved.Input.detach(), layer, attention);
            if (normalized) pass.Save(rows, joined, DecoderOp.TensorBackwardResidual);
            Advance(attention);
            return new(_version, Export(joined));
        }

        bool self = request.Op == phases.First;
        rows.requires_grad_(true);
        var result = ProjectPart(rows, layer, self, pass, ct);
        pass.Save(rows, result, self ? phases.BackwardFirst : phases.BackwardSecond,
            TensorTraining.Replays(_shape, Definition.Workload, layer));
        if (self && !phases.FirstResidual) result = pass.SplitState(result, _shape.StateSpace!.Projected);
        else if (leader && TensorCalls.LocalResidual(_shape, Definition.Workload))
        {
            pass.Next = DecoderOp.TensorTrainResidual;
            return new(_version, Export(result));
        }
        Advance(self);
        return new(_version, Export(result));

        void Advance(bool attention)
        {
            if (attention) pass.Next = phases.Second;
            else if (++pass.Layer < _shape.Layers) pass.Next = firstPart;
            else if (leader) pass.Next = DecoderOp.TensorTrainOutput;
            else
            {
                _forwarded++;
                pass.Next = pass.Parts.Peek().Backward;
            }
        }
    }

    private Tensor MergeResidual(Tensor contribution, Tensor residual, int layer, bool attention) =>
        _hybrid?.AddResidual(contribution, residual, layer, attention) ??
        _gated?.AddResidual(contribution, residual, layer, attention) ??
        _blocks[layer].AddResidual(contribution, residual, attention);

    private Tensor ProjectPart(Tensor rows, int layer, bool attention, TensorPass pass, CancellationToken ct)
    {
        if (_stateBlocks != null)
            return pass.Lengths is { } segments
                ? TransformSegments(rows, segments, (input, _, _) => _stateBlocks[layer].TrainingPart(input, attention, ct))
                : _stateBlocks[layer].TrainingPart(rows, attention, ct);
        if (_hybrid != null)
            return attention ? _hybrid.OperatorPart(rows, layer, 0, null, ct, pass.Lengths)
                : _hybrid.FeedForwardPart(rows, layer, ct);
        if (_gated != null)
            return attention ? _gated.AttentionPart(rows, layer, null, 0, pass.Count, ct, pass.Lengths)
                : _gated.FeedForwardPart(rows, layer, ct);
        var block = _blocks[layer];
        if (!attention) return block.FeedForwardPart(rows, null, pass.Count, null, ct);
        if (pass.Lengths is { } lengths && ExtendedRotation(pass.Count, lengths))
            return TransformSegments(rows, lengths, (segment, length, _) => Attention(segment, length, null));
        return Attention(rows, pass.Count, pass.Lengths);

        Tensor Attention(Tensor input, int count, int[]? segments)
        {
            var frequencies = RotationFrequencies(ExtendedRotation(count, segments));
            return block.TrainingAttentionPart(input, Rotation(frequencies, input, 0, count,
                segments, _shape.WindowFor(layer), false, null), count, ct);
        }
    }

    private DecoderReply ExchangeGradient(DecoderRequest request)
    {
        var shape = Definition.Config.Shape;
        var slice = Definition.Layers.Slice!;
        bool write = request.Op == DecoderOp.TensorWriteGradient;
        if (_training != request.Session || _completed == 0 || _completed != _forwarded || _tensorPass != null ||
            request.Position != _gradientTile || _readingGradient != write || write != (request.Activations != null))
            throw new InvalidOperationException("Unexpected tensor gradient barrier.");
        var tile = TensorTraining.Tile.At(shape, Definition.Workload.AdapterRank, slice, request.Position);
        var values = _adapters.ExchangeGradient(_shape, tile, request.Activations);
        _readingGradient = !write;
        if (write) ++_gradientTile;
        return new(_version, write ? null : values);
    }

    private bool TensorGradientsReady()
    {
        if (Definition.Layers.Slice is not { } slice) return true;
        var model = Definition.Config.Shape;
        return _tensorPass == null && !_readingGradient && _gradientTile ==
            (TensorTraining.Synchronizes(model, slice) ? TensorTraining.Tiles(model, Definition.Workload.AdapterRank) : 0);
    }
}
