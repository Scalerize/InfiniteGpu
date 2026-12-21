using InfiniteGPU.Compute.Execution;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

public sealed partial class DecoderStage
{
    private sealed record Frame(Tensor? Input, Tensor Output, int Tokens) : IDisposable
    {
        public void Dispose()
        {
            Input?.Dispose();
            Output.Dispose();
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
        if (request.Op == DecoderOp.Forward)
        {
            if (_training.HasValue && _training != request.Session || request.Position != _forwarded ||
                _prepared || _frames.Count >= Definition.Workload.ConcurrentSequences || _forwarded == int.MaxValue)
                throw new InvalidOperationException("Out-of-order training forward or stage capacity exceeded.");
            _training = request.Session;
            var input = LoadInput(request, out var count);
            if (request.SequenceLengths is { } lengths && lengths.Sum() != count)
                throw new InvalidDataException("Causal segments do not match the hidden states.");
            if (!Definition.First) input.requires_grad_(true);
            var output = Transform(input, count, 0, null, ct, request.SequenceLengths);
            var values = Definition.Last && Definition.Projects ? null : Export(output);
            _frames.Add(_forwarded++, new(Definition.First ? null : input.DetachFromDisposeScope(),
                output.DetachFromDisposeScope(), count));
            return new(_version, values);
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
                var gradient = Import(request.Activations, frame.Tokens);
                frame.Output.backward(new[] { gradient });
                return new(_version, Complete(frame));
            }
            case DecoderOp.Prepare:
            {
                if (_prepared || requested != _forwarded || _completed != _forwarded || _frames.Count != 0 ||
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
        var projection = Projection;
        var targets = TokenTensor(labels);
        // Bound each FP32 logits tile to 32 MiB. The vocabulary is never split: every target
        // sees the same complete softmax, including the final, possibly shorter row group.
        const int maxElements = 8 * 1024 * 1024;
        int maxRows = Math.Max(1, maxElements / _shape.Vocabulary);
        double number;
        Tensor? gradient = null;
        if (labels.Length <= maxRows)
        {
            if (!Definition.Last) features.requires_grad_(true);
            number = BackwardLoss(features, projection, targets, weight);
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
                double mean = BackwardLoss(part, projection, targets.narrow(0, start, count),
                    weight * count / labels.Length);
                sum += count * mean;
                using var slice = part.grad ?? throw new InvalidOperationException("Missing projection gradient.");
                gradient.narrow(0, start, count).copy_(slice);
            }
            number = sum / labels.Length;
            ct.ThrowIfCancellationRequested();
            if (Definition.Last) features.backward(new[] { gradient });
        }

        _expectedTokens = total;
        _supervised += labels.Length;
        _projected++;
        if (Definition.Last) return new(_version, Complete(frame), Loss: number);
        return new(_version, Export(gradient!), Loss: number);
    }

    private double BackwardLoss(Tensor features, Tensor projection, Tensor targets, double weight)
    {
        using var scope = NewDisposeScope();
        var logits = FrozenLinear.Project(features, projection, null, _deviceExtension);
        if (logits.dtype != ScalarType.Float32) logits = logits.to_type(ScalarType.Float32);
        var loss = F.cross_entropy(logits, targets);
        var number = loss.item<float>();
        if (!float.IsFinite(number)) throw new ArithmeticException("Invalid cross entropy.");
        if (weight == 1) loss.backward();
        else (loss * weight).backward();
        return number;
    }

    private float[]? Complete(Frame frame)
    {
        float[]? result = null;
        if (frame.Input is not null)
        {
            using var gradient = frame.Input.grad ?? throw new InvalidOperationException("Missing input gradient.");
            result = Export(gradient);
        }
        _frames.Remove(_completed++);
        frame.Dispose();
        return result;
    }

    private void DiscardTraining()
    {
        foreach (var frame in _frames.Values) frame.Dispose();
        _frames.Clear();
        _adapters.Clear();
        _training = null;
        _forwarded = _projected = _completed = _expectedTokens = _supervised = 0;
        _prepared = false;
    }
}
