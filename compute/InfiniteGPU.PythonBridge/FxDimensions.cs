using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Tracks only the public names needed by the sender. No label enters the provider protocol.</summary>
internal sealed class FxDimensions
{
    private readonly Dictionary<int, DimensionNames> _layouts = [];
    private int _processed;
    private bool _hasNames;

    internal static LibrarySchema? Named(FxStep step)
    {
        if (step.Call is not { } call || !AtenOperations.HasDimensionNames(call.Name, call.Overload)) return null;
        return AtenOperations.Resolve(call.Name, call.Overload) ?? throw Invalid();
    }

    internal void Remember(int slot, DimensionNames? names, int count = 1)
    {
        if (names == null) return;
        _hasNames |= names.Named;
        for (int i = 0; i < count; ++i) _layouts.Add(slot + i, names);
    }

    private DimensionNames Required(int slot) => _layouts.GetValueOrDefault(slot) ?? throw Invalid();

    internal FxStep Bind(FxStep step, LibrarySchema schema, out DimensionNames result)
    {
        var call = step.Call ?? throw Invalid();
        var source = schema.Name == "empty" ? new DimensionNames([]) : Required(call.Slots[0]);
        int destinations = schema.Inputs.Count(i => i.Out);
        int reads = call.Slots.Length - destinations;
        if (schema.Name is "cat" or "concat" or "concatenate")
        {
            for (int i = 1; i < reads; ++i) source = source.Unify(Required(call.Slots[i]), false);
        }
        else
        {
            for (int i = 1; i < reads; ++i)
                if (_layouts.GetValueOrDefault(call.Slots[i])?.Named == true) throw Invalid();
        }
        var binding = DimensionBinding.Resolve(schema, source, call.Arguments);
        result = binding.Result;
        for (int i = reads; i < call.Slots.Length; ++i)
        {
            if (_layouts.GetValueOrDefault(call.Slots[i]) is { Named: true } target &&
                !result.Labels.SequenceEqual(target.Labels)) throw Invalid();
        }
        // Regular validation, alias analysis and private-write checks still apply to this step.
        return step with { Call = call with { Name = binding.Positional.Name, Overload = binding.Positional.Overload,
            Arguments = binding.Arguments } };
    }

    internal int[] Align(FxAtenCall call, int inputCount, List<FxStep> steps)
    {
        var args = call.Arguments.Values;
        var slots = call.Slots;
        DimensionAlignment[] alignments = call.Name switch
        {
            "align_tensors" when args.Length == 0 => DimensionAlignment.Together(Array.ConvertAll(slots, Required)),
            "align_as" when args.Length == 0 && slots.Length == 2 =>
                [DimensionAlignment.To(Required(slots[0]), Required(slots[1]).Labels.AsSpan())],
            "align_to" when args is [AtenDimensionList { Name: "names" } names] && slots.Length == 1 =>
                [DimensionAlignment.To(Required(slots[0]), names.Labels)],
            "align_to" when args is [AtenDimensionList { Name: "order" } order, AtenInteger { Name: "ellipsis_idx" } gap]
                && slots.Length == 1 => [DimensionAlignment.To(Required(slots[0]), order.Labels, checked((int)gap.Value))],
            _ => throw Invalid()
        };
        var results = new int[alignments.Length];
        for (int i = 0; i < alignments.Length; ++i)
        {
            var plan = alignments[i];
            int source = slots[i];
            if (plan.Permutation.Length == 0) source = Append("alias", source, new());
            else source = Append("permute", source, new(new AtenIntegers("dims", [.. plan.Permutation])));
            foreach (int axis in plan.Insertions)
                source = Append("unsqueeze", source, new(new AtenInteger("dim", axis)));
            results[i] = source;
            Remember(source, plan.Result);
        }
        _processed = steps.Count;
        return results;

        int Append(string name, int slot, AtenArguments attributes)
        {
            if (steps.Count >= InfiniteGPU.Runtime.TensorRegion.MaximumSteps) throw Invalid();
            int next = inputCount + steps.Count;
            var step = new FxStep(FxOp.Aten, slot, Call: new(name, "", [slot], attributes));
            step.Validate(next);
            steps.Add(step);
            return next;
        }
    }

    internal void Propagate(int inputCount, IReadOnlyList<FxStep> steps)
    {
        if (!_hasNames)
        {
            _processed = steps.Count;
            return;
        }
        for (; _processed < steps.Count; ++_processed)
        {
            int destination = inputCount + _processed;
            if (_layouts.ContainsKey(destination)) continue;
            var step = steps[_processed];
            var left = _layouts.GetValueOrDefault(step.Input);
            var right = step.Other is int index ? _layouts.GetValueOrDefault(index) : null;
            if (step.Call is { } call)
            {
                if (call.Name is "clone" or "alias" or "detach" or "contiguous")
                    Remember(destination, left);
                else if (call.Slots.Any(slot => _layouts.GetValueOrDefault(slot)?.Named == true))
                    throw Invalid();
                continue;
            }
            if (left?.Named != true && right?.Named != true) continue;
            switch (step.Op)
            {
                case FxOp.Sin or FxOp.Cos or FxOp.Square or FxOp.Exp or FxOp.Log or FxOp.Tanh or FxOp.Sigmoid
                    or FxOp.Neg or FxOp.IsNaN or FxOp.Softmax or FxOp.LogSoftmax:
                    Remember(destination, left);
                    break;
                case FxOp.Add or FxOp.Subtract or FxOp.Multiply or FxOp.Greater or FxOp.Less or FxOp.GreaterOrEqual
                    or FxOp.LessOrEqual or FxOp.Equal:
                    if (left == null || step.Other.HasValue && right == null) throw Invalid();
                    Remember(destination, right == null ? left : left.Unify(right, true));
                    break;
                case FxOp.Sum or FxOp.Mean or FxOp.Product or FxOp.Min or FxOp.Max:
                    if (step.Other.HasValue) throw Invalid();
                    break;
                default:
                    throw Invalid();
            }
        }
    }

    internal DimensionNames?[]? Outputs(IReadOnlyList<int> outputs)
    {
        if (!_hasNames || !outputs.Any(i => _layouts.GetValueOrDefault(i)?.Named == true)) return null;
        return [.. outputs.Select(i => _layouts.GetValueOrDefault(i) is { Named: true } names ? names : null)];
    }

    internal static DimensionNames Read(Frame f, nint tensor, ReadOnlySpan<long> shape)
    {
        int named = Api.PyObject_IsTrue(f.Invoke(tensor, "has_names"));
        if (named < 0) throw Frame.Failed();
        if (named == 0) return new(new string?[shape.Length], shape);
        nint none = f.Attr(f.Import("builtins"), "None");
        string?[] names = [.. f.Items(f.Attr(tensor, "names"), DimensionNames.MaximumRank)
            .Select(label => label == none ? null : Frame.Name(label))];
        return new(names, shape);
    }

    internal static nint Restore(Frame f, nint tensor, DimensionNames? names)
    {
        if (names is not { Named: true }) return tensor;
        if (Frame.Count(f.Attr(tensor, "shape")) != names.Rank) throw Invalid();
        nint none = f.Attr(f.Import("builtins"), "None");
        return f.Invoke(tensor, "rename", [.. names.Labels.Select(name => name == null ? none : f.String(name))]);
    }

    private static NotSupportedException Invalid() => new("Unsupported named tensor layout or observable metadata mutation.");
}
