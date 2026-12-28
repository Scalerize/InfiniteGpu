using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Single-owner cache for one interpreter. A compiled Python callback keeps its
/// index for the entire invocation. Evicting a live plan would silently change its meaning.</summary>
internal sealed class FxPlanStore
{
    internal const int MaximumPlans = 4096;
    internal const int MaximumSteps = 131072;
    private const long MaximumBytes = 64L << 20;
    private readonly List<FxPlan> _plans = [];
    private readonly Dictionary<(int Source, string Layout), int> _specializations = [];
    private readonly List<(TensorInspection[] Tensors, EnvironmentRead Observations)> _sources = [];
    private int _stepsRemaining = MaximumSteps;
    private long _bytesRemaining = MaximumBytes;

    internal int Count => _plans.Count;
    internal int NextId => Count < MaximumPlans ? Count :
        throw new InvalidDataException("This interpreter has reached its compiled FX plan limit.");
    internal FxPlan this[int index] => (uint)index < Count ? _plans[index] :
        throw new InvalidDataException("Unknown compiled FX plan.");

    internal int RegisterSource(TensorInspection[]? inspection = null, EnvironmentRead observations = EnvironmentRead.None)
    {
        inspection ??= [];
        if (_sources.Count >= MaximumPlans || inspection.Length > Runtime.TensorRegion.MaximumInputs ||
            _bytesRemaining < 2L * inspection.Length + 56L)
            throw new InvalidDataException("This interpreter has reached its dynamic FX source limit.");
        _bytesRemaining -= 2L * inspection.Length + 56L;
        _sources.Add((inspection, observations));
        return _sources.Count - 1;
    }

    internal ReadOnlySpan<TensorInspection> Inspection(int source) => (uint)source < _sources.Count
        ? _sources[source].Tensors : throw new InvalidDataException("Unknown FX source.");
    internal EnvironmentRead Observations(int source) => (uint)source < _sources.Count
        ? _sources[source].Observations : throw new InvalidDataException("Unknown FX source.");

    internal int Specialize(int source, string layout, Func<int, FxPlan> bind, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((uint)source >= _sources.Count || layout.Length != 64) throw new InvalidDataException("Unknown FX source.");
        if (_specializations.TryGetValue((source, layout), out int cached)) return cached;
        var plan = bind(NextId);
        Add(plan, ct);
        _specializations.Add((source, layout), plan.Region.Id);
        return plan.Region.Id;
    }

    internal void Add(FxPlan plan, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var region = plan.Region;
        if (region.Id != NextId || region.InputCount != plan.TensorArguments.Length ||
            plan.ArgumentCount < region.InputCount || region.Steps.Count < 1)
            throw new InvalidDataException("Invalid compiled FX plan.");
        if (region.Steps.Count > _stepsRemaining)
            throw new InvalidDataException("Compiled FX plans exceed the instruction budget.");

        // Charge retained descriptors, slot arrays and typed attributes, including each
        // occurrence of shared objects. This is separate from the per-call tensor budget.
        // The fixed charges include object headers, collection backing arrays and padding.
        long remaining = _bytesRemaining - 512L - 16L * (plan.ArgumentCount + (long)region.Outputs.Count);
        if (plan.OutputNames is { } outputs)
        {
            if (outputs.Length != region.Outputs.Count) throw new InvalidDataException("Mismatched FX output names.");
            remaining -= 64L + 8L * outputs.Length;
            foreach (var names in outputs)
                if (names != null)
                    remaining -= 160L + names.Labels.Sum(label => 48L + 2L * (label?.Length ?? 0));
        }
        foreach (var step in region.Steps)
        {
            ct.ThrowIfCancellationRequested();
            remaining -= 128;
            if (step.Call is { } call)
            {
                remaining -= 512L + 4L * call.Slots.Length + 2L * (call.Name.Length + call.Overload.Length);
                if (call.Map is { } map)
                    remaining -= 192L + 2L * (map.Name.Length + map.Overload.Length + map.Revision.Length);
                foreach (var attribute in call.Arguments.Values)
                {
                    remaining -= 128L + 2L * attribute.Name.Length;
                    if (attribute is AtenIntegers vector) remaining -= 8L * vector.Values.Length;
                    if (attribute is AtenFloats floats) remaining -= 4L * floats.Values.Length;
                    if (attribute is AtenText text) remaining -= 2L * text.Value.Length;
                }
            }
            if (remaining < 0) throw new InvalidDataException("Compiled FX plans exceed the descriptor budget.");
        }
        _plans.Add(plan);
        _bytesRemaining = remaining;
        _stepsRemaining -= region.Steps.Count;
    }
}
