using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridge;

/// <summary>One sender callback's tensor keys. Only local ordinals participate in a dictionary
/// operation. Neither addresses nor Python equality methods leave this callback.</summary>
internal sealed class TensorIdentities
{
    private readonly Dictionary<nint, int> _ordinals = [];
    private readonly Dictionary<int, nint> _symbols = [];
    private readonly Tensors? _direct;
    private Dictionary<int, ScalarValue>? _values;

    internal TensorIdentities() { }
    internal TensorIdentities(Frame f, nint torch) => _direct = new(f, torch);

    internal void Remember(nint item, int ordinal, ScalarValue? value = null)
    {
        if (item == 0 || (uint)ordinal >= CollectionValue.Limit) throw Invalid();
        _ordinals.Add(item, ordinal);
        _symbols.TryAdd(ordinal, item);
        if (value is { } number) (_values ??= []).TryAdd(ordinal, number);
    }

    internal bool TryGet(nint item, out ModelElement reference, bool compareValues = false)
    {
        if (!_ordinals.TryGetValue(item, out int slot))
        {
            if (_direct == null || !_direct.IsTensor(item))
            {
                reference = default;
                return false;
            }
            slot = _symbols.Count;
            Remember(item, slot);
        }
        reference = compareValues ? ModelElement.TensorValue(slot, Read(item, slot)) : ModelElement.TensorKey(slot);
        return true;
    }

    private ScalarValue Read(nint item, int slot)
    {
        if (_values != null && _values.TryGetValue(slot, out var number)) return number;
        if (_direct == null) throw Invalid();
        var value = _direct.Metadata(item, TensorInspection.Element).Element ?? throw Invalid();
        (_values ??= []).Add(slot, value);
        return value;
    }

    internal nint Resolve(int ordinal) => _symbols.TryGetValue(ordinal, out var item) ? item : throw Invalid();

    private static NotSupportedException Invalid() => new("Unknown or excessive tensor identity.");
}
