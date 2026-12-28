using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Compile static, row-major pooling coordinates. One bounded table serves every channel.</summary>
public sealed class IndexedPoolLayout
{
    private const int TableCells = (1 << 20) / sizeof(long);
    private readonly IndexedPooling _operation;
    private readonly TensorSpec _source;
    private readonly int _offset;
    public TensorSpec Output { get; }
    public int Channels { get; }
    public int Volume { get; }
    public int Windows { get; }
    public int Width { get; }
    public long Workspace { get; }
    public long Work { get; }

    public IndexedPoolLayout(IndexedPooling op, TensorSpec input, bool paired = false)
    {
        _operation = op;
        _source = input;
        _offset = input.Dimensions.Length - op.SpatialRank;
        if (_offset is not (1 or 2) || input.Type != ScalarType.Float32 || paired && op.Indices) throw Invalid();
        var dims = input.Dimensions.AsSpan();
        Channels = checked((int)(dims[0] * (_offset == 1 ? 1 : dims[1])));
        Volume = input.Bytes / sizeof(float) / Channels;
        long[] shape;
        if (op.Windows is { } fixedWindows)
        {
            shape = _offset == 2 ? fixedWindows.OutputShape(dims) : fixedWindows.OutputShape([1, .. dims])[1..];
        }
        else shape = [.. dims[.._offset], .. op.OutputSize];
        Output = new(op.Indices ? ScalarType.Int64 : ScalarType.Float32, shape);
        Windows = Output.Bytes / (op.Indices ? sizeof(long) : sizeof(float)) / Channels;
        if (Windows > TableCells) throw TooLarge();
        int width = 1;
        for (int d = 0; d < op.SpatialRank; ++d)
        {
            int longest = 0;
            for (int i = 0; i < shape[d + _offset]; ++i) longest = Math.Max(longest, Axis(d, i).Count);
            if (longest > TableCells / Windows / width) throw TooLarge();
            width *= longest;
        }
        Width = width;
        long results = (long)Windows * Channels, cells = results * Width;
        bool indices = paired || op.Indices;
        if (cells > int.MaxValue / (indices ? sizeof(long) : sizeof(float))) throw TooLarge();
        // Flattened input, constant table, gathered samples, NaN mask and its numeric form.
        // Three index tensors select first maxima or last NaNs, plus the test for NaN presence.
        Workspace = (3L + shape.Length + Windows * Width) * sizeof(long) + input.Bytes +
            cells * (2 * sizeof(float) + sizeof(bool)) +
            results * (3 * sizeof(long) + sizeof(float) + sizeof(bool));
        Work = 6 * cells + 2 * results;
        if (!op.Indices)
        {
            Workspace += results * sizeof(float);
            Work += results;
        }
        if (indices)
        {
            Workspace += (3 + cells + results) * sizeof(long);
            Work += results;
        }
    }

    // Repeat the last valid source index to equalize the row lengths. Repetition
    // preserves both the first tie for finite numbers and the last tie for NaNs.
    public long[] Coordinates(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var table = new long[Windows * Width];
        Span<Segment> axes = stackalloc Segment[_operation.SpatialRank];
        for (int row = 0; row < Windows; ++row)
        {
            ct.ThrowIfCancellationRequested();
            int pixel = row, entries = 1;
            for (int i = axes.Length - 1; i >= 0; --i)
            {
                int size = (int)Output.Dimensions[_offset + i];
                axes[i] = Axis(i, pixel % size);
                pixel /= size;
                entries *= axes[i].Count;
            }
            int start = row * Width;
            for (int k = 0; k < entries; ++k)
            {
                if ((k & 4095) == 0) ct.ThrowIfCancellationRequested();
                long index = 0, multiplier = 1;
                int sample = k;
                for (int i = axes.Length - 1; i >= 0; --i)
                {
                    var axis = axes[i];
                    index += multiplier * (axis.Start + axis.Stride * (sample % axis.Count));
                    sample /= axis.Count;
                    multiplier *= _source.Dimensions[_offset + i];
                }
                table[start + k] = index;
            }
            table.AsSpan(start + entries, Width - entries).Fill(table[start + entries - 1]);
        }
        return table;
    }

    private readonly record struct Segment(long Start, long Stride, int Count);

    private Segment Axis(int dimension, int output)
    {
        long source = _source.Dimensions[dimension + _offset];
        if (_operation.Windows == null)
        {
            long length = _operation.OutputSize[dimension];
            long low = output * source / length;
            long high = ((output + 1L) * source + length - 1) / length;
            return new(low, 1, checked((int)(high - low)));
        }
        var axis = _operation.Windows.Axes[dimension];
        long begin = output * axis.Stride - axis.Before;
        long first = begin < 0 ? (-begin + axis.Dilation - 1) / axis.Dilation : 0;
        begin += first * axis.Dilation;
        if (begin >= source || first >= axis.Kernel) throw Invalid();
        long count = Math.Min(axis.Kernel - first, (source - begin - 1) / axis.Dilation + 1);
        return new(begin, axis.Dilation, checked((int)count));
    }

    private static NotSupportedException TooLarge() =>
        new("The one-MiB coordinate table or an intermediate indexed pool exceeds its bound.");

    private static InvalidDataException Invalid() =>
        new("Invalid indexed pooling shape, empty window or type.");
}
