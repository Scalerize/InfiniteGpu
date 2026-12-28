using System.Collections.ObjectModel;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.PythonBridge;

/// <summary>One first-order FX invocation and its saved tensors. The sender owns tensor identity,
/// selection and accumulation. An executor sees only the compact forward and reverse regions.</summary>
public sealed class FxGradientContext
{
    private readonly FxRegion _source;
    private readonly IFxExecutor _executor;
    private readonly FxTensor[] _leaves;
    private readonly bool[] _trainable;
    private readonly HashSet<int> _retained = [];
    private readonly Dictionary<int, FxTensor> _gradients = [];
    private FxTensor[]? _saved;
    private bool _started;

    public long Id { get; }

    public FxGradientContext(long id, FxRegion source, IReadOnlyList<FxTensor> inputs, IFxExecutor executor)
    {
        ArgumentNullException.ThrowIfNull(executor);
        if (id < 0 || !FxRegion.ValidSize(source.InputCount, source.Steps.Count, source.Outputs.Count) ||
            source.InputCount != inputs.Count || inputs.Distinct(ReferenceEqualityComparer.Instance).Count() != inputs.Count)
            throw Invalid();
        _ = source.BackwardId();
        Id = id;
        _source = source;
        _leaves = [.. inputs];
        _trainable = new bool[inputs.Count];
        _executor = executor;
    }

    /// <summary>Configure a leaf before recording the forward pass. Keep the original object's identity.</summary>
    public FxTensor RequiresGradient(LibrarySchema command, int input, bool enabled = true)
    {
        if (AtenOperations.GradientKind(command) != GradientAction.SetTrainable || _started ||
            (uint)input >= _leaves.Length || enabled && _leaves[input].Type != FxElementType.Float32) throw Invalid();
        _trainable[input] = enabled;
        return _leaves[input];
    }

    public IReadOnlyList<FxTensor> Forward(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (_started || !_trainable.Contains(true)) throw Invalid();
        _ = FxGradients.FrozenTargets(_source, id => _trainable[id]);
        var forward = FxGradients.Forward(_source);
        var binding = FxBinding.ForExecution(forward, _leaves, FxBinding.DesktopRegionBytes, true, token);
        FxGradients.CheckBackwardBudget(_source, binding);
        // Keep a private snapshot across calls. A later write by a caller must not affect a derivative.
        var inputs = Array.ConvertAll(_leaves, Copy);
        var outputs = _executor.Execute(forward, inputs, token);
        token.ThrowIfCancellationRequested();
        binding.ValidateOutputs(outputs);
        var logical = binding.ForInterpreter(outputs);
        _saved = [.. inputs, .. logical.Select(Copy)];
        _started = true;
        return _source.Outputs.Select(i => Copy(_saved[i])).ToArray();
    }

    public void RetainGradient(LibrarySchema command, int slot)
    {
        if (AtenOperations.GradientKind(command) != GradientAction.Retain || _saved == null ||
            (uint)slot >= _saved.Length || _saved[slot].Type != FxElementType.Float32 || !Differentiable(slot))
            throw Invalid();
        if (slot >= _leaves.Length) _retained.Add(slot);
    }

    /// <summary>grad returns the selected values without populating leaf gradients. backward updates
    /// leaves after a successful reverse call, once per invocation, even after a transport retry.</summary>
    public IReadOnlyList<FxTensor> Reverse(LibrarySchema command, IReadOnlyList<int>? inputs = null,
        IReadOnlyList<FxTensor?>? seeds = null, bool retainGraph = false, bool createGraph = false,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var action = AtenOperations.GradientKind(command) ?? throw Invalid();
        bool read = action == GradientAction.Differentiate;
        bool select = read || action == GradientAction.AccumulateInputs;
        if (_saved == null || createGraph || action is not (GradientAction.Differentiate or GradientAction.Accumulate or
            GradientAction.AccumulateInputs or GradientAction.AccumulateList) ||
            action is GradientAction.Accumulate or GradientAction.AccumulateInputs && _source.Outputs.Count != 1 ||
            select != (inputs != null) || read && inputs!.Count == 0 || inputs?.Count > _leaves.Length ||
            seeds != null && seeds.Count != _source.Outputs.Count) throw Invalid();

        var selected = inputs is { Count: > 0 } ? inputs.ToList() :
            Enumerable.Range(0, _leaves.Length).Where(i => _trainable[i]).ToList();
        if (selected.Any(i => (uint)i >= _leaves.Length || !_trainable[i]) ||
            selected.Distinct().Count() != selected.Count) throw Invalid();
        if (!read) selected.AddRange(_retained.Order());

        var cotangents = new FxTensor[_source.Outputs.Count];
        for (int i = 0; i < cotangents.Length; ++i)
        {
            var output = _saved[_source.Outputs[i]];
            if (seeds?[i] is { } value)
            {
                value.Validate();
                cotangents[i] = value;
            }
            else if (output.Type == FxElementType.Float32 && output.Data.Length == sizeof(float))
                cotangents[i] = new(FxElementType.Float32, [.. output.Shape], BitConverter.GetBytes(1f));
            else throw Invalid();
        }

        var reverse = FxGradients.Backward(_source, _saved, cotangents, selected, read ? null : _gradients);
        var binding = FxBinding.ForExecution(reverse.Region, reverse.Inputs, FxBinding.DesktopRegionBytes, true, token);
        var result = _executor.Execute(reverse.Region, reverse.Inputs, token);
        token.ThrowIfCancellationRequested();
        binding.ValidateOutputs(result);
        var values = binding.ForInterpreter(result);
        if (values.Count != selected.Count) throw Invalid();
        for (int i = 0; i < selected.Count; ++i)
            if (values[i].Type != FxElementType.Float32 ||
                !values[i].Shape.AsSpan().SequenceEqual(_saved[selected[i]].Shape)) throw Invalid();
        var copies = values.Select(Copy).ToArray();
        if (!read)
            for (int i = 0; i < selected.Count; ++i) _gradients[selected[i]] = copies[i];
        if (!retainGraph) _saved = null;
        return read ? copies : [];
    }

    public FxTensor? Gradient(int slot)
    {
        if ((uint)slot >= _leaves.Length + _source.Steps.Count) throw Invalid();
        return _gradients.TryGetValue(slot, out var value) ? Copy(value) : null;
    }

    public IReadOnlyDictionary<FxTensor, FxTensor> GetGradients(LibrarySchema command, long contextId)
    {
        if (AtenOperations.GradientKind(command) != GradientAction.ReadContext || contextId != Id) throw Invalid();
        var values = new Dictionary<FxTensor, FxTensor>(ReferenceEqualityComparer.Instance);
        foreach (var (index, gradient) in _gradients)
            if (index < _leaves.Length) values.Add(_leaves[index], Copy(gradient));
        return new ReadOnlyDictionary<FxTensor, FxTensor>(values);
    }

    private bool Differentiable(int slot)
    {
        if (slot < _leaves.Length) return _trainable[slot];
        var depends = new bool[slot + 1];
        _trainable.CopyTo(depends, 0);
        for (int i = _leaves.Length; i <= slot; ++i)
        {
            var step = _source.Steps[i - _leaves.Length];
            depends[i] = step.Call is { } call
                ? call.Slots.Any(port => depends[port])
                : depends[step.Input] || step.Other is { } right && depends[right];
        }
        return depends[slot];
    }

    private static FxTensor Copy(FxTensor value) => value with { Shape = [.. value.Shape], Data = [.. value.Data] };

    private static NotSupportedException Invalid() =>
        new("Unsupported first-order gradient request or expired execution context.");
}
