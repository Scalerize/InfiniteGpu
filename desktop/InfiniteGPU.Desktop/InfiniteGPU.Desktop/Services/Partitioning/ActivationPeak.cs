using System;
using System.Numerics;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>
/// Activation lifetimes inserted in arbitrary order. A value is live through its
/// final consumer, including the point where that consumer allocates its outputs.
/// The largest prefix of allocation/release events is the peak live byte count.
/// </summary>
internal sealed class ActivationPeak
{
    private readonly record struct Events(long Change, long Peak);

    private readonly int _count;
    private readonly int _leaves;
    private readonly Events[] _tree;

    public ActivationPeak(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        _count = count;
        _leaves = checked((int)BitOperations.RoundUpToPowerOf2((uint)count));
        _tree = new Events[checked(_leaves * 2)];
    }

    public long Bytes => _tree[1].Peak;

    public void Add(int first, int lastUse, long bytes)
    {
        if (lastUse < _count - 1) Change(lastUse + 1, -bytes);
        Change(first, bytes);
    }

    private void Change(int time, long delta)
    {
        checked
        {
            int index = _leaves + time;
            long value = _tree[index].Change + delta;
            _tree[index] = new(value, Math.Max(0, value));
            while ((index >>= 1) > 0)
            {
                ref readonly var left = ref _tree[index * 2];
                ref readonly var right = ref _tree[index * 2 + 1];
                _tree[index] = new(left.Change + right.Change, Math.Max(left.Peak, left.Change + right.Peak));
            }
        }
    }
}
