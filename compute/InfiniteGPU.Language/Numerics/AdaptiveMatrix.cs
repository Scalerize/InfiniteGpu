using System.Diagnostics;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Numerics;

/// <summary>
/// Stage-local selection for immutable dense operators. A stage only retains transformations of weights
/// it has already reused. The entire cache and trial storage share one reservation in its placement.
/// </summary>
internal sealed partial class AdaptiveMatrix(long workspaceBytes, double tolerance = 1e-5) : IDisposable
{
    private readonly record struct Key(MatrixShape Shape, bool Biased, int Threads, bool Transposed, Operation Direction);
    private enum Operation { Inference, Forward, Backward }
    private sealed class Plan
    {
        internal readonly KernelChoice Choice = new();
        internal double Error;
        internal Tensor? Probe;
    }

    private readonly Dictionary<Key, Plan> _plans = [];
    private readonly HashSet<Tensor> _seen = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Tensor, WinogradWeights> _cached = new(ReferenceEqualityComparer.Instance);
    internal long RetainedBytes { get; private set; }
    internal long MaximumBytes { get; private set; }
    internal int Trials { get; private set; }
    internal int GradientTrials { get; private set; }
    internal int FastCalls { get; private set; }
    internal IEnumerable<KernelChoice> Choices => _plans.Values.Select(p => p.Choice);
    internal int SelectedCount => Choices.Count(c => c.Selected);
    internal double LargestError => _plans.Values.Select(p => p.Error).DefaultIfEmpty().Max();

    internal Tensor Linear(Tensor input, Tensor weight, Tensor? bias = null) =>
        Linear(input, weight, bias, Operation.Inference);

    private Tensor Linear(Tensor input, Tensor weight, Tensor? bias, Operation direction)
    {
        if (workspaceBytes <= 0 || tolerance <= 0 || input.dtype != ScalarType.Float32 ||
            weight.dtype != ScalarType.Float32 || !input.is_cpu() || !weight.is_cpu() ||
            is_grad_enabled() || weight.requires_grad || !input.is_contiguous() ||
            weight.dim() != 2 || !weight.is_contiguous() && weight.stride(0) != 1 || input.dim() < 2 || input.size(-1) != weight.size(1) ||
            bias is not null && (bias.dim() != 1 || bias.size(0) != weight.size(0) ||
                bias.dtype != ScalarType.Float32 || !bias.is_cpu() || bias.requires_grad))
            return F.linear(input, weight, bias);
        long inner = weight.size(1);
        var shape = new MatrixShape(inner > 0 ? input.numel() / inner : 0, inner, weight.size(0));
        if (!shape.WorthMeasuring || shape.TrialBytes > workspaceBytes) return F.linear(input, weight, bias);

        // The extra combinations cannot amortize on the first (often only) use of a checkpoint tensor.
        if (direction == Operation.Inference && _seen.Add(weight)) return F.linear(input, weight, bias);
        _cached.TryGetValue(weight, out var prepared);
        long need = prepared == null ? shape.TrialBytes : shape.ScratchBytes;
        if (need > workspaceBytes - RetainedBytes) return F.linear(input, weight, bias);
        var key = new Key(shape, bias is not null, get_num_threads(), !weight.is_contiguous(), direction);
        if (!_plans.TryGetValue(key, out var plan)) _plans.Add(key, plan = new() { Probe = weight });
        var choice = plan.Choice;
        if (direction == Operation.Inference && !choice.Decided) plan.Probe ??= weight;
        if (choice.Decided && !choice.Selected) return F.linear(input, weight, bias);
        if (direction != Operation.Backward && !choice.Decided && !ReferenceEquals(plan.Probe, weight))
            return F.linear(input, weight, bias);

        bool training = direction != Operation.Inference;
        if (training && !choice.Decided && _remainingTrials == 0) return F.linear(input, weight, bias);
        bool trial = !choice.Decided;
        bool check = choice.TestingFirst || training && trial || !trial && prepared == null;
        if (!choice.Begin(out long start))
        {
            var ordinary = F.linear(input, weight, bias);
            choice.End(start);
            if (choice.Decided && !choice.Selected) Release(weight);
            return ordinary;
        }

        // A probe never contributes to the output. Otherwise even a rejected candidate can
        // change downstream results, depending on how many timing samples the worker took.
        // Measure the reusable operator, leaving the budget free between probes.
        MaximumBytes = Math.Max(MaximumBytes, RetainedBytes + need);
        using var scope = NewDisposeScope();
        var terms = prepared ?? new WinogradWeights(weight);
        try
        {
            if (trial)
            {
                if (training) _remainingTrials--;
                start = Stopwatch.GetTimestamp();
            }
            var result = terms.Multiply(input, bias);
            if (start != 0)
            {
                Trials++;
                if (direction == Operation.Backward) GradientTrials++;
                choice.Register(Stopwatch.GetTimestamp() - start);
            }
            if (trial || check)
            {
                var reference = F.linear(input, weight, bias);
                if (check)
                {
                    plan.Error = Math.Max(plan.Error, RelativeError(result, reference));
                    if (!double.IsFinite(plan.Error) || plan.Error > tolerance) choice.Reject();
                }
                if (trial || !choice.Selected) return reference.MoveToOuterDisposeScope();
            }
            if (prepared == null)
            {
                _cached.Add(weight, terms);
                RetainedBytes += shape.TransformBytes;
                prepared = terms;
            }
            FastCalls++;
            return result.MoveToOuterDisposeScope();
        }
        finally
        {
            if (prepared == null) terms.Dispose();
            if (choice.Decided && !choice.Selected) Release(weight);
        }
    }

    private static double RelativeError(Tensor result, Tensor expected)
    {
        using var scope = NewDisposeScope();
        double scale = expected.norm().item<float>();
        double error = (result - expected).norm().item<float>();
        if (scale == 0 && error == 0) return 0;
        return double.IsFinite(scale) ? error / scale : double.PositiveInfinity;
    }

    private void Release(Tensor weight)
    {
        if (!_cached.Remove(weight, out var terms)) return;
        RetainedBytes -= weight.numel() * sizeof(float);
        terms.Dispose();
    }

    // Aborting a graph may leave transformed operators and strided aliases from the previous
    // pass. Release those allocations immediately while retaining the timing decisions.
    internal void ClearCache()
    {
        foreach (var item in _cached.Values) item.Dispose();
        _cached.Clear();
        foreach (var transpose in _transposes.Values) transpose.Dispose();
        _transposes.Clear();
        _seen.Clear();
        foreach (var (key, plan) in _plans)
            if (key.Direction == Operation.Inference) plan.Probe = null;
        RetainedBytes = 0;
    }

    public void Dispose()
    {
        ClearCache();
        _plans.Clear();
        _seen.Clear();
    }
}
