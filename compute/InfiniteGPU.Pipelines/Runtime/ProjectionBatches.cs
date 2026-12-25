namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>Keep the same memory ceiling and number of matrix products while
/// avoiding a small final product that can switch CPU accumulation kernels.</summary>
internal readonly struct ProjectionBatches
{
    private readonly int _length, _rows, _longer;
    internal int Count { get; }

    internal ProjectionBatches(int length, int capacity, bool balance = true)
    {
        if (length < 1 || capacity < 1) throw new InvalidDataException("Invalid projection dimensions.");
        _length = length;
        Count = 1 + (length - 1) / capacity;
        (_rows, _longer) = balance ? Math.DivRem(length, Count) : (capacity, 0);
    }

    internal (int Start, int Rows) this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            int first = index * _rows + Math.Min(index, _longer);
            return (first, Math.Min(_length - first, index < _longer ? _rows + 1 : _rows));
        }
    }
}
