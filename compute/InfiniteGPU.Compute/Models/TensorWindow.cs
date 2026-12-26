namespace InfiniteGPU.Compute.Models;

/// <summary>One rectangular view of a physical vector or matrix. A zero column
/// count keeps full rows. The default value preserves the entire tensor.</summary>
internal readonly record struct TensorWindow(int FirstRow, int Rows, int FirstColumn = 0, int Columns = 0,
    int ColumnPlanes = 0, int RowPlanes = 1, ProjectionBands Outer = default)
{
    internal static TensorWindow Outputs(long[] dimensions, int width, int first, int count, int planes = 1)
    {
        if (dimensions.Length is < 1 or > 3 || planes < 1 || planes != 1 && dimensions.Length != 3)
            throw TensorSource.Invalid();
        long height = dimensions.Length == 3 ? dimensions[1] : dimensions[0];
        if (height % planes != 0) throw TensorSource.Invalid();
        return Project(height / planes, width, first, count) with { RowPlanes = planes };
    }

    internal static TensorWindow Inputs(long[] dimensions, int width, int first, int count)
    {
        if (dimensions.Length is not (2 or 3) || dimensions[^2] is <= 0 or > int.MaxValue)
            throw TensorSource.Invalid();
        var columns = Project(dimensions[^1], width, first, count);
        return new(0, (int)dimensions[^2], columns.FirstRow, columns.Rows);
    }

    // A logical input channel can occupy a fraction of a physical unit in packed
    // storage. Both cuts must coincide with whole units in the source file.
    internal static TensorWindow Project(long units, int width, int first, int count)
    {
        if (units <= 0 || width <= 0 ||
            first < 0 || count <= 0 || first > width - count) throw TensorSource.Invalid();
        long start = checked(first * units);
        long length = checked(count * units);
        if (start % width != 0 || length % width != 0) throw TensorSource.Invalid();
        return new(checked((int)(start / width)), checked((int)(length / width)));
    }

    internal long[] Dimensions(long[] original)
    {
        if (this == default) return original;
        if (Outer.Tiles > 0)
        {
            if (original.Length is < 1 or > 3 || original[0] % Outer.Tiles != 0 ||
                FirstRow < 0 || Rows < 1 || FirstRow > original[0] / Outer.Tiles - Rows) throw TensorSource.Invalid();
            return [(long)Rows * Outer.Tiles, .. original.AsSpan(1)];
        }
        if (ColumnPlanes > 1)
        {
            if (original.Length is not (1 or 2) || original[^1] % ColumnPlanes != 0 || FirstColumn < 0 || Columns < 1 ||
                FirstColumn > original[^1] / ColumnPlanes - Columns) throw TensorSource.Invalid();
            long total = (long)ColumnPlanes * Columns;
            return original.Length == 1 ? [total] : [original[0], total];
        }
        if (original.Length is < 1 or > 3 || RowPlanes < 1 || FirstRow < 0 || Rows <= 0 ||
            FirstColumn < 0 || Columns < 0 || Columns == 0 && FirstColumn != 0 ||
            Columns != 0 && (original.Length < 2 || FirstColumn > original[^1] - Columns))
            throw TensorSource.Invalid();
        if (original.Length == 3)
        {
            if (original[1] % RowPlanes != 0 || FirstRow > original[1] / RowPlanes - Rows ||
                Columns != 0 && (RowPlanes != 1 || Rows != original[1])) throw TensorSource.Invalid();
            return [original[0], (long)Rows * RowPlanes, Columns == 0 ? original[2] : Columns];
        }
        if (FirstRow > original[0] - Rows || RowPlanes != 1) throw TensorSource.Invalid();
        return original.Length == 1 ? [Rows] : [Rows, Columns == 0 ? original[1] : Columns];
    }

    internal WeightSlice Select(WeightSlice tensor)
    {
        var source = tensor.Dimensions;
        var compact = Dimensions(source);
        if (compact.AsSpan().SequenceEqual(source)) return tensor;
        var layout = tensor.SourceLayout;
        if (layout is { Stride: not 0 } || tensor.Length <= 0 || tensor.Offset < 0 ||
            tensor.Length != TensorSource.ByteLength(tensor.DType, source)) throw TensorSource.Invalid();

        bool transpose = layout?.Kernel == true;
        var (skip, stride, rows) = Coordinates(source, compact, tensor.DType, transpose);
        long bytes = TensorSource.ByteLength(tensor.DType, compact);
        long span = rows == 0 ? bytes : checked((rows - 1) * stride + bytes / rows);
        if (skip > tensor.Length - span) throw TensorSource.Invalid();
        long start = checked(tensor.Offset + skip);
        if (Parts(start, source, compact, tensor.DType) is { } bands)
        {
            if (layout != null || bands[^1].Start + bands[^1].Length > tensor.Offset + tensor.Length)
                throw TensorSource.Invalid();
            return tensor with
            {
                Offset = start, Dimensions = compact, Length = bytes, PreviousPayloadEnd = -1,
                SourceLayout = new(false, bands, -1) { Split = true }
            };
        }

        // HDF5 chunks can contain physical holes. Retain at most the original
        // chunk count, regardless of how many output rows the rank owns.
        var parts = layout?.Parts == null ? null : Clip(layout.Parts, skip, span);
        return tensor with
        {
            Offset = parts?[0].Start ?? start,
            Dimensions = compact,
            Length = bytes,
            PreviousPayloadEnd = -1,
            SourceLayout = layout == null && stride == 0 ? null :
                new(transpose, parts, -1) { Stride = stride, StrideRows = rows }
        };
    }

    internal TensorPart[]? Parts(long start, long[] source, long[] compact, string dtype)
    {
        if (Outer.WideBands == 0 || compact.AsSpan().SequenceEqual(source)) return null;
        long full = TensorSource.ByteLength(dtype, source);
        return Outer.Parts(start, checked(FirstRow * (full / source[0])), full / Outer.Tiles,
            TensorSource.ByteLength(dtype, compact) / Outer.Tiles);
    }

    // TensorFlow/Flax kernels are stored in the transposed order. Select
    // physical bytes first. The ordinary converter transposes the compact view.
    internal (long Skip, long Stride, long Rows) Coordinates(long[] source, long[] compact, string dtype, bool transpose)
    {
        if (compact.AsSpan().SequenceEqual(source)) return default;
        if (transpose && source.Length != 2) throw TensorSource.Invalid();
        checked
        {
            long unit = TensorSource.ByteLength(dtype, []);
            if (Outer.Tiles > 0)
            {
                if (transpose)
                {
                    // A fused transposed QKV kernel repeats the same three
                    // output bands in every physical input row.
                    if (Outer.Tiles < 2 || Outer.WideBands != 0) throw TensorSource.Invalid();
                    return (FirstRow * unit, source[0] / Outer.Tiles * unit, source[1] * Outer.Tiles);
                }
                long full = TensorSource.ByteLength(dtype, source);
                long start = FirstRow * (full / source[0]);
                return Outer.Tiles > 1 && Outer.WideBands == 0 ? (start, full / Outer.Tiles, Outer.Tiles) : (start, 0, 0);
            }
            if (ColumnPlanes > 1)
            {
                // GPT-2 QKV and tiled recurrent values have several equally
                // wide projections per row. Transposed planes are contiguous.
                long step = transpose ? unit * source[0] : unit;
                long repeats = transpose || source.Length == 1 ? ColumnPlanes : ColumnPlanes * source[0];
                return (FirstColumn * step, source[^1] / ColumnPlanes * step, repeats);
            }
            if (source.Length == 3)
            {
                // Stacked experts share one rank interval. In fused storage
                // each expert has a gate plane followed by an up plane.
                long rowBytes = source[2] * unit;
                if (Columns > 0)
                    return source[0] * source[1] == 1 ? (FirstColumn * unit, 0, 0) :
                        (FirstColumn * unit, rowBytes, source[0] * source[1]);
                long planes = source[0] * RowPlanes;
                return planes == 1 ? (FirstRow * rowBytes, 0, 0) :
                    (FirstRow * rowBytes, source[1] / RowPlanes * rowBytes, planes);
            }
            int row = transpose ? 1 : 0;
            long rows = compact[row];
            long stride = TensorSource.ByteLength(dtype, source) / source[row];
            long skip = (transpose ? FirstColumn : FirstRow) * stride + (transpose ? FirstRow : FirstColumn) * unit;
            return rows > 1 && compact.Length == 2 && compact[1 - row] < source[1 - row]
                ? (skip, stride, rows) : (skip, 0, 0);
        }
    }

    private static TensorPart[] Clip(TensorPart[] parts, long skip, long length)
    {
        var result = new List<TensorPart>();
        foreach (var part in parts)
        {
            if (skip >= part.Length)
            {
                skip -= part.Length;
                continue;
            }
            long take = Math.Min(length, part.Length - skip);
            result.Add(new(checked(part.Start + skip), take));
            length -= take;
            if (length == 0) return result.ToArray();
            skip = 0;
        }
        throw TensorSource.Invalid();
    }
}
