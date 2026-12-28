namespace InfiniteGPU.Compute.Operators;

public sealed partial class TensorCollective
{
    /// <summary>Move shards to another axis, or change ownership on the same axis.
    /// Only the intersection of each source and destination is sent. Its transpose
    /// reverses these exact intersections, including uneven and asymmetric cuts.</summary>
    public static TensorCollective AllToAll(ReadOnlySpan<int> shape, int sourceAxis, ReadOnlySpan<int> sources,
        int targetAxis, ReadOnlySpan<int> targets)
    {
        CheckGroup(sources.Length, 0);
        CheckGroup(targets.Length, 0);
        var source = new Layout(shape, sourceAxis, sources);
        var target = new Layout(shape, targetAxis, targets);
        var moves = new List<TensorMovement>();
        for (int sender = 0; sender < sources.Length; sender++)
        for (int receiver = 0; receiver < targets.Length; receiver++)
        {
            if (source.Axis != target.Axis)
            {
                var read = target.Region(receiver, source, sender);
                var write = source.Region(sender, target, receiver);
                moves.Add(new(sender, receiver, read, write));
                continue;
            }

            var (start, width) = source.Bands[sender];
            var (offset, length) = target.Bands[receiver];
            int begin = Math.Max(start, offset), end = Math.Min(start + width, offset + length);
            if (begin < end)
                moves.Add(new(sender, receiver, source.Overlap(sender, begin, end), target.Overlap(receiver, begin, end)));
        }
        return new(Exchange.AllToAll, Math.Max(sources.Length, targets.Length), moves);
    }

    private sealed class Layout
    {
        internal readonly int Axis;
        internal readonly (int Offset, int Width)[] Bands;
        // The global dense tensor need never exist. A mesh may redistribute a
        // value larger than an array if every participant's local piece fits.
        private readonly long _outer, _inner;
        private readonly int _width;
        private static readonly long MaximumElements = (long)Array.MaxLength * MaximumParticipants;

        internal Layout(ReadOnlySpan<int> shape, int axis, ReadOnlySpan<int> widths)
        {
            if (axis < 0) axis += shape.Length;
            if ((uint)axis >= (uint)shape.Length || shape[axis] < 1)
                throw new InvalidDataException("Invalid tensor partition axis.");
            Axis = axis;
            _width = shape[axis];
            _outer = Product(shape[..axis]);
            _inner = Product(shape[(axis + 1)..]);
            if (_outer > MaximumElements / _inner / _width)
                throw new InvalidDataException("This tensor must be tiled before redistribution.");
            Bands = new (int, int)[widths.Length];
            int cursor = 0;
            for (int rank = 0; rank < widths.Length; ++rank)
            {
                int count = widths[rank];
                if (count < 1 || cursor > _width - count)
                    throw new InvalidDataException("Invalid tensor partition width.");
                Bands[rank] = (cursor, count);
                cursor += count;
            }
            if (cursor != _width) throw new InvalidDataException("An incomplete partition cannot be exchanged.");
        }

        internal TensorRegion Region(int part, Layout? local = null, int rank = 0)
        {
            long rows = _outer, unit = _inner;
            if (local != null)
            {
                // In the local tensor the other axis already has its assigned width.
                if (local.Axis < Axis) rows = rows / local._width * local.Bands[rank].Width;
                else unit = unit / local._width * local.Bands[rank].Width;
            }
            var (offset, size) = Bands[part];
            return Local(rows, unit, _width, offset, size);
        }

        internal TensorRegion Overlap(int rank, int begin, int end)
        {
            var (offset, size) = Bands[rank];
            return Local(_outer, _inner, size, begin - offset, end - begin);
        }

        private static TensorRegion Local(long rows, long unit, int stride, int offset, int width)
        {
            if (rows > Array.MaxLength / unit / stride)
                throw new InvalidDataException("A local tensor must fit its storage before redistribution.");
            return new((int)rows, (int)unit * stride, (int)unit * offset, (int)unit * width);
        }

        private static long Product(ReadOnlySpan<int> dimensions)
        {
            long count = 1;
            foreach (int d in dimensions)
            {
                if (d < 1 || count > MaximumElements / d) throw new InvalidDataException("Invalid tensor dimensions.");
                count *= d;
            }
            return count;
        }
    }
}
