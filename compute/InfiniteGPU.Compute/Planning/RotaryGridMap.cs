namespace InfiniteGPU.Compute.Planning;

public readonly record struct RotaryGrid(int Start, int Height, int Width, int Frames = 1);

/// <summary>Maps sequential cache offsets to time, row and column coordinates. Adjacent text
/// continues from the largest occupied coordinate. Only one prefill chunk is materialized.</summary>
public sealed class RotaryGridMap
{
    private readonly record struct SpanInfo(RotaryGrid Grid, int End, int Offset);
    private readonly SpanInfo[] _spans;
    private readonly int _finalOffset;

    // Every rank of a mixed batch expects the same three coordinates per token.
    // Text advances by one on each axis, with no visual offsets.
    public static RotaryGridMap Text { get; } = new();

    private RotaryGridMap() => _spans = [];

    public RotaryGridMap(ReadOnlySpan<RotaryGrid> grids)
    {
        if (grids.IsEmpty) throw new InvalidDataException("A visual rotary map needs a grid.");
        _spans = new SpanInfo[grids.Length];
        int end = 0, offset = 0;
        for (int i = 0; i < grids.Length; i++)
        {
            var grid = grids[i];
            if (grid.Start < end || grid.Height < 1 || grid.Width < 1 || grid.Frames < 1)
                throw new InvalidDataException("Invalid or overlapping rotary grid.");
            int rows = checked(grid.Height * grid.Width * grid.Frames);
            end = checked(grid.Start + rows);
            _spans[i] = new(grid, end, offset);
            offset += rows - Math.Max(grid.Frames, Math.Max(grid.Height, grid.Width));
        }
        _finalOffset = offset;
    }

    public int[] Read(int start, int count)
    {
        if (start < 0 || count < 1 || start > int.MaxValue - count)
            throw new InvalidDataException("Invalid rotary coordinate range.");
        int low = 0, high = _spans.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_spans[middle].End <= start) low = middle + 1;
            else high = middle;
        }
        var values = GC.AllocateUninitializedArray<int>(checked(3 * count));
        int index = low, j = 0;
        for (int position = start; position < start + count; ++position)
        {
            if (index < _spans.Length && position >= _spans[index].End) index++;
            if (index == _spans.Length || position < _spans[index].Grid.Start)
            {
                int offset = index < _spans.Length ? _spans[index].Offset : _finalOffset;
                values[j] = values[j + 1] = values[j + 2] = position - offset;
            }
            else
            {
                var (grid, _, offset) = _spans[index];
                int local = position - grid.Start, origin = grid.Start - offset;
                int row = Math.DivRem(local, grid.Width, out int column);
                int time = Math.DivRem(row, grid.Height, out int height);
                values[j] = origin + time;
                values[j + 1] = origin + height;
                values[j + 2] = origin + column;
            }
            j += 3;
        }
        return values;
    }
}
