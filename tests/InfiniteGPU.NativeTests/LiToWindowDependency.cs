using System.Runtime.InteropServices;
using InfiniteGPU.Pipelines.Geometry;
using static TorchSharp.torch;

/// <summary>Backward dependency closure of the learned shifted-window stack. For each requested
/// output interval retain precisely the contributing input points, then trim the halo after each block.</summary>
internal sealed class LiToWindowDependency
{
    private readonly int _count;
    private readonly int[][] _windows;

    internal LiToWindowDependency(Tensor positions, float width, int tile)
    {
        _count = checked((int)positions.size(0));
        _windows = new int[2][];
        for (int shift = 0; shift < 2; ++shift)
        {
            using var scope = NewDisposeScope();
            var plan = new LiToWindowPlan(positions, width, shift == 1, tile);
            var order = MemoryMarshal.Cast<byte, long>(plan.Order.bytes);
            var labels = new int[_count];
            int group = 0;
            foreach (var batch in plan.Batches)
                for (int window = 0; window < batch.Windows; ++window)
                {
                    foreach (var id in order.Slice(batch.First + window * batch.Length, batch.Length)) labels[id] = group;
                    group++;
                }
            _windows[shift] = labels;
        }
    }

    internal int[][] Plan(int index, int branches, int layers, int attention, bool halo, int interval)
    {
        int first = index * _count / branches, end = (index + 1) * _count / branches;
        var rows = new int[layers + 1][];
        rows[^1] = Enumerable.Range(first, end - first).ToArray();
        var required = new bool[_count];
        var selected = new bool[_count];
        for (int i = layers - 1; i >= 0; --i)
        {
            if (i == layers - 1 || (i + 1) % interval == 0)
            {
                Array.Clear(required);
                Array.Fill(required, true, first, end - first);
            }
            if (halo)
            {
                for (int j = attention - 1; j >= 0; --j)
                {
                    Array.Clear(selected);
                    var labels = _windows[j % 2];
                    for (int p = 0; p < _count; ++p)
                        if (required[p]) selected[labels[p]] = true;
                    for (int p = 0; p < _count; ++p)
                        if (selected[labels[p]]) required[p] = true;
                }
            }
            rows[i] = Enumerable.Range(0, _count).Where(p => required[p]).ToArray();
        }
        return rows;
    }

    // A window can be sent as a unit at each self-attention step. Order windows by
    // their first cell, then choose the cut nearest the target number of rows.
    internal int[][] WholeWindows(int branches, bool shifted)
    {
        int[] labels = _windows[shifted ? 1 : 0];
        var windows = Enumerable.Range(0, _count).GroupBy(row => labels[row]).ToArray();
        if (windows.Length < branches) throw new InvalidDataException("Too few independent windows for this trial.");
        var owners = Enumerable.Range(0, branches).Select(_ => new List<int>()).ToArray();
        int owner = 0, total = 0;
        for (int i = 0; i < windows.Length; ++i)
        {
            int target = checked((owner + 1) * _count / branches);
            int next = total + windows[i].Count();
            if (owner < branches - 1 && owners[owner].Count > 0 &&
                (windows.Length - i == branches - owner - 1 || Math.Abs(target - total) <= Math.Abs(target - next)))
                ++owner;
            owners[owner].AddRange(windows[i]);
            total = next;
        }
        return Array.ConvertAll(owners, cells => cells.Order().ToArray());
    }

    internal static Tensor Select(Tensor values, int[] indices)
    {
        using var select = tensor(Array.ConvertAll(indices, i => (long)i));
        return values.index_select(0, select);
    }

    internal static Tensor Trim(Tensor values, int[] input, int[] target)
    {
        if (input.Length == target.Length) return values;
        var rows = new int[target.Length];
        int i = 0;
        for (int j = 0; j < target.Length; ++j)
        {
            while (i < input.Length && input[i] < target[j]) ++i;
            if (i == input.Length || input[i] != target[j]) throw new InvalidDataException("A dependency was lost.");
            rows[j] = i;
        }
        var result = Select(values, rows);
        values.Dispose();
        return result;
    }
}
