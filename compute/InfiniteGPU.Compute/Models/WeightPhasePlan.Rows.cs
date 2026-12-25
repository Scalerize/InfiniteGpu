namespace InfiniteGPU.Compute.Models;

internal sealed partial class WeightPhasePlan
{
    // One descriptor per matrix, even if a small PC needs hundreds of thousands
    // of requests. The private IPC still only accepts a bounded ordinal.
    internal sealed record RowPlan(TensorShape[] Members, int First, int Height, long Stride, int Rows)
    {
        internal TensorShape Tensor => Members[0];
        // Validate the full physical source even when the lease covers a shorter prefix.
        internal int SourceRows => checked((int)Tensor.Dimensions[0]);
        internal int Count => 1 + (Rows - 1) / Height;
        internal int End => checked(First + Count);
        internal int Part(int row)
        {
            if ((uint)row >= (uint)Rows) throw new ArgumentOutOfRangeException(nameof(row));
            return checked(First + row / Height);
        }
        internal int StartRow(int index)
        {
            if (index < First || index >= End) throw new InvalidDataException("Invalid projection group.");
            return checked((index - First) * Height);
        }
        internal int HeightAt(int index) => Math.Min(Height, Rows - StartRow(index));
        internal static long[] Dimensions(long[] original, int height) => original.Length == 3
            ? [height, original[1], original[2]] : [height, original[1]];

        internal TensorShape[] Shapes(int index)
        {
            int height = HeightAt(index);
            return Array.ConvertAll(Members, t => t with { Dimensions = Dimensions(t.Dimensions, height) });
        }
    }

    private readonly Dictionary<string, RowPlan> _byName = new(StringComparer.Ordinal);
    internal RowPlan[] Intervals { get; private set; } = [];
    internal int Count => Intervals.Length == 0 ? Groups.Length : Intervals[^1].End;

    internal RowPlan? RowsFor(string name) => _byName.GetValueOrDefault(name);

    internal RowPlan Find(int index)
    {
        int left = 0, right = Intervals.Length;
        while (left < right)
        {
            int mid = left + (right - left) / 2;
            var range = Intervals[mid];
            if (index < range.First) right = mid;
            else if (index >= range.End) left = mid + 1;
            else return range;
        }
        throw new InvalidDataException("The phase is outside the assigned projection rows.");
    }

    private static long RowStride(Unit unit, TensorShape[] tensors)
    {
        // A stack has one common expert axis across gate, up, down and scales.
        // Other projections may be split along a common physical row axis.
        var tensor = tensors[unit.Start];
        if (!unit.Matrix || tensor.Packing is { Channels: true } ||
            tensor.Dimensions.Length != (unit.SplitStack ? 3 : 2) ||
            !unit.SplitStack && tensor.Name.Contains(".experts.", StringComparison.Ordinal)) return 0;
        long rows = tensor.Dimensions[0];
        if (rows is <= 1 or > int.MaxValue) return 0;
        for (int i = unit.Start + 1; i < unit.End; i++)
            if (tensors[i].Dimensions.Length != tensor.Dimensions.Length || tensors[i].Dimensions[0] != rows) return 0;
        return unit.Bytes % rows == 0 ? unit.Bytes / rows : 0;
    }

    private void AddIntervals(List<(TensorShape[] Tensors, long Stride, int Rows)> matrices, long room)
    {
        var ranges = new RowPlan[matrices.Count];
        int first = Groups.Length;
        for (int i = 0; i < ranges.Length; i++)
        {
            var (tensors, stride, rows) = matrices[i];
            var range = new RowPlan(tensors, first, checked((int)Math.Min(rows, room / stride)), stride, rows);
            foreach (var t in tensors)
            {
                if (!t.Auxiliary) _byName.Add(t.Name, range);
                _parts.Add(t.Name, first);
            }
            ranges[i] = range;
            first = range.End;
        }
        Intervals = ranges;
    }
}
