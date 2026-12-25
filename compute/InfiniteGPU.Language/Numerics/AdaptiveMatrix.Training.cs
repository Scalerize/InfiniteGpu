using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

internal sealed partial class AdaptiveMatrix
{
    // One stable strided view per eligible frozen matrix. The views share checkpoint storage.
    private readonly Dictionary<Tensor, Tensor> _transposes = new(ReferenceEqualityComparer.Instance);
    private int _remainingTrials = int.MaxValue;

    // Let a stage amortize exploration over successive requests. A long stack of different
    // shapes should not trigger dozens of extra products in one short-lived update.
    internal void BeginTrainingPass() => _remainingTrials = 1;

    internal bool CanMeasure(MatrixShape shape) =>
        shape.Reserve(workspaceBytes) != 0 || shape.ForInputGradient().Reserve(workspaceBytes) != 0;

    internal bool CanTrain(Tensor input, Tensor weight, Tensor? bias)
    {
        if (workspaceBytes <= 0 || tolerance <= 0 || input.dtype != ScalarType.Float32 ||
            weight.dtype != ScalarType.Float32 || !input.is_cpu() || !weight.is_cpu() ||
            weight.requires_grad || bias?.requires_grad == true || input.dim() != 2 || weight.dim() != 2 ||
            input.size(1) != weight.size(1) || !weight.is_contiguous() && weight.stride(0) != 1)
            return false;
        var shape = new MatrixShape(input.size(0), weight.size(1), weight.size(0));
        bool transposed = !weight.is_contiguous();
        bool forward = input.is_contiguous() && Candidate(shape, bias is not null, transposed, Operation.Forward, weight);
        bool backward = input.requires_grad &&
            Candidate(shape.ForInputGradient(), false, !transposed, Operation.Backward, weight);
        return forward || backward;
    }

    private bool Candidate(MatrixShape shape, bool biased, bool transposed, Operation direction, Tensor weight)
    {
        if (!shape.WorthMeasuring || shape.TrialBytes > workspaceBytes) return false;
        var key = new Key(shape, biased, get_num_threads(), transposed, direction);
        if (_plans.TryGetValue(key, out var plan))
        {
            if (plan.Choice.Decided ? !plan.Choice.Selected : _remainingTrials == 0 || !ReferenceEquals(plan.Probe, weight))
                return false;
            var operand = direction == Operation.Backward ? _transposes.GetValueOrDefault(weight) : weight;
            bool prepared = operand is not null && _cached.ContainsKey(operand);
            return (prepared ? shape.ScratchBytes : shape.TrialBytes) <= workspaceBytes - RetainedBytes;
        }
        // A repeated shape across many layers is not a repeated weight. Calibrate only one
        // immutable matrix per geometry, and only from its second use onward.
        _plans.Add(key, new Plan { Probe = weight });
        return false;
    }

    // Only the frozen operator runs without a graph. FrozenLinear owns dX and the low-rank
    // branches remain ordinary differentiable TorchSharp operations.
    internal Tensor Forward(Tensor input, Tensor weight, Tensor? bias)
    {
        using var guard = no_grad();
        return Linear(input, weight, bias, Operation.Forward);
    }

    internal Tensor InputGradient(Tensor gradient, Tensor weight)
    {
        var shape = new MatrixShape(gradient.size(0), weight.size(0), weight.size(1));
        if (!gradient.is_contiguous() || !Candidate(shape, false, weight.is_contiguous(), Operation.Backward, weight))
            return gradient.mm(weight);
        using var guard = no_grad();
        if (!_transposes.TryGetValue(weight, out var transposed))
            _transposes.Add(weight, transposed = weight.t().DetachFromDisposeScope());
        return Linear(gradient, transposed, null, Operation.Backward);
    }
}
