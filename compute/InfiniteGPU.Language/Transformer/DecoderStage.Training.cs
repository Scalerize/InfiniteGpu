using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

public sealed partial class DecoderStage
{
    private sealed record Frame(Tensor? Input, Tensor Output, int Tokens, Tensor?[]? Boundaries = null,
        int[]? Lengths = null, LookupBatch Lookups = default) : IDisposable
    {
        internal void Retain()
        {
            Input?.DetachFromDisposeScope();
            Output.DetachFromDisposeScope();
            if (Boundaries != null)
                foreach (var boundary in Boundaries) boundary?.DetachFromDisposeScope();
        }

        public void Dispose()
        {
            Input?.Dispose();
            Output.Dispose();
            if (Boundaries != null)
                foreach (var boundary in Boundaries) boundary?.Dispose();
        }
    }

    private readonly Dictionary<int, Frame> _frames = [];
    private int _forwarded;
    private int _projected;
    private int _completed;
    private int _supervised;
    private int _expectedTokens;
    private bool _prepared;

    private DecoderReply Train(DecoderRequest request, CancellationToken ct)
    {
        if (Definition.Layers.Slice != null && request.Op >= DecoderOp.TensorTrainInput)
            return TrainPart(request, ct);
        if (request.Op == DecoderOp.Forward)
        {
            if (_training.HasValue && _training != request.Session || request.Position != _forwarded ||
                _prepared || _frames.Count >= Definition.Workload.ConcurrentSequences || _forwarded == int.MaxValue)
                throw new InvalidOperationException("Out-of-order training forward or stage capacity exceeded.");
            _training = request.Session;
            var input = LoadInput(request, out var count, ct);
            if (request.SequenceLengths is { } lengths && lengths.Sum() != count)
                throw new InvalidDataException("Causal segments do not match the hidden states.");
            if (!Definition.First) input.requires_grad_(true);
            var frame = ForwardFrame(input, count, request.SequenceLengths, _lookups?.Receive(request, count) ?? default, ct);
            if (!frame.Output.requires_grad)
                throw new InvalidOperationException("The training forward pass did not produce an adapter gradient graph.");
            var values = Definition.Last && Definition.Projects ? null : Export(frame.Output);
            _frames.Add(_forwarded++, frame);
            frame.Retain();
            return new(_version, values) { LookupRows = _lookups?.Send(request, null, ct) };
        }

        if (_training != request.Session) throw new InvalidOperationException("Unknown training step.");
        var requested = request.Position == 0 ? 1 : request.Position;
        switch (request.Op)
        {
            case DecoderOp.Loss:
                return ProjectLoss(request, ct);
            case DecoderOp.Backward:
            {
                if (_prepared || Definition.Projects && Definition.Last || request.Position != _completed ||
                    Definition.Projects && request.Position >= _projected || !_frames.TryGetValue(request.Position, out var frame))
                    throw new InvalidOperationException("No corresponding forward pass.");
                var gradient = Import(request.Activations, frame.Tokens, Definition.Last ? _shape.Width : _shape.StateWidth);
                frame.Output.backward(new[] { gradient });
                ct.ThrowIfCancellationRequested();
                return new(_version, Complete(frame, ct));
            }
            case DecoderOp.Prepare:
            {
                if (_prepared || requested != _forwarded || _completed != _forwarded || _frames.Count != 0 || !TensorGradientsReady() ||
                    Definition.Projects && (_projected != _completed || _supervised != _expectedTokens))
                    throw new InvalidOperationException("Training batch is incomplete.");
                var norm = _adapters.CheckGradients();
                _prepared = true;
                return new(_version, SquaredNorm: norm);
            }
            case DecoderOp.Commit:
                if (!_prepared || requested != _completed || _version == int.MaxValue)
                    throw new InvalidOperationException("Missing prepared batch.");
                _adapters.Apply(request.StepSize);
                _version++;
                DiscardTraining();
                return new(_version);
            default:
                throw new InvalidOperationException("Invalid training transition.");
        }
    }

    private DecoderReply ProjectLoss(DecoderRequest request, CancellationToken ct)
    {
        if (!Definition.Projects || _prepared || request.Position != _projected ||
            !_frames.TryGetValue(request.Position, out var frame) ||
            request.Tokens is not { Length: > 0 } labels || labels.Length != frame.Tokens ||
            Definition.Last && request.Activations != null)
            throw new InvalidOperationException("Invalid training projection.");
        ValidateTokens(labels);
        var weight = request.StepSize == 0 ? 1 : request.StepSize;
        if (!double.IsFinite(weight) || weight is <= 0 or > 1 || labels.Length / weight > int.MaxValue + .5)
            throw new InvalidDataException("Invalid microbatch weight.");
        // Reject inconsistent denominators and missing/duplicate targets before permitting a commit.
        var total = checked((int)Math.Round(labels.Length / weight));
        if ((_projected != 0 && _expectedTokens != total) || _supervised > total - labels.Length ||
            Math.Abs(weight - (double)labels.Length / total) > 1e-14)
            throw new InvalidDataException("Inconsistent supervised token count.");

        var features = Definition.Last ? frame.Output : Import(request.Activations, labels.Length);
        var projection = _weights.Projection(Head);
        // The streamed CPU path normalizes across vocabulary slices in a single pass.
        // The autograd path tiles only the token rows, keeping each complete distribution.
        var source = projection.Rows;
        bool streamed = source != null && TiledHead.Supports(source, features);
        var targets = streamed ? null : TokenTensor(labels);
        int maxRows = VocabularyTiles.TokenRows(_shape, Definition.Workload);
        double number;
        Tensor? gradient = null;
        if (streamed)
        {
            (number, gradient) = TiledHead.LossAndGradient(source!, features, labels, weight, ct, OutputScale);
            ct.ThrowIfCancellationRequested();
            if (Definition.Last) features.backward([gradient]);
            ct.ThrowIfCancellationRequested();
        }
        else if (labels.Length <= maxRows)
        {
            if (!Definition.Last) features.requires_grad_(true);
            number = BackwardLoss(features, projection, targets!, weight, ct);
            if (!Definition.Last)
                gradient = features.grad ?? throw new InvalidOperationException("Missing projection gradient.");
        }
        else
        {
            int tiles = (labels.Length + maxRows - 1) / maxRows;
            int rows = (labels.Length + tiles - 1) / tiles;
            gradient = empty_like(features);
            double sum = 0;
            for (int start = 0; start < labels.Length; start += rows)
            {
                ct.ThrowIfCancellationRequested();
                using var scope = NewDisposeScope();
                int count = Math.Min(rows, labels.Length - start);
                // Detached views share storage. Free each head graph before the next tile, then
                // traverse the decoder graph exactly once using the assembled feature gradient.
                var part = features.narrow(0, start, count).detach().requires_grad_(true);
                double mean = BackwardLoss(part, projection, targets!.narrow(0, start, count),
                    weight * count / labels.Length, ct);
                sum += count * mean;
                using var slice = part.grad ?? throw new InvalidOperationException("Missing projection gradient.");
                gradient.narrow(0, start, count).copy_(slice);
            }
            number = sum / labels.Length;
            ct.ThrowIfCancellationRequested();
            if (Definition.Last) features.backward(new[] { gradient });
            ct.ThrowIfCancellationRequested();
        }

        _expectedTokens = total;
        _supervised += labels.Length;
        _projected++;
        if (Definition.Last) return new(_version, Complete(frame, ct), Loss: number);
        return new(_version, Export(gradient!), Loss: number);
    }

    private double BackwardLoss(Tensor features, FrozenMatrix projection, Tensor targets, double weight, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var logits = projection.Project(features, null, ct, _matrix, _deviceExtension);
        logits = ScoreCap.Apply(logits, OutputScale);
        if (logits.dtype != ScalarType.Float32) logits = logits.to_type(ScalarType.Float32);
        // The extra dispatches cost more than the saved memory traffic on tiny CPU batches.
        // Keep the native device operation for accelerators and the small-vocabulary case.
        if (logits.is_cpu() && logits.numel() >= 8192)
            return TokenLoss.Backward(logits, targets, weight, ct);
        var loss = F.cross_entropy(logits, targets);
        var number = loss.item<float>();
        if (!float.IsFinite(number)) throw new ArithmeticException("Invalid cross entropy.");
        if (weight == 1) loss.backward();
        else (loss * weight).backward();
        ct.ThrowIfCancellationRequested();
        return number;
    }

    private float[]? Complete(Frame frame, CancellationToken ct)
    {
        _weights.Gradient?.Check();
        Replay(frame, ct);
        float[]? result = null;
        if ((!Definition.First || _tensorPass != null) && frame.Input is not null)
        {
            using var gradient = frame.Input.grad ?? throw new InvalidOperationException("Missing input gradient.");
            result = Export(gradient);
        }
        _frames.Remove(_completed);
        if (_tensorPass != null) _tensorPass.Next = _tensorPass.Parts.Peek().Backward;
        else _completed++;
        frame.Dispose();
        return result;
    }

    private void DiscardTraining()
    {
        _weights.DiscardPending();
        foreach (var frame in _frames.Values) frame.Dispose();
        _frames.Clear();
        _tensorPass?.Dispose();
        _tensorPass = null;
        _gradientTile = 0;
        _readingGradient = false;
        _adapters.Clear();
        _training = null;
        _forwarded = _projected = _completed = _expectedTokens = _supervised = 0;
        _prepared = false;
    }
}
