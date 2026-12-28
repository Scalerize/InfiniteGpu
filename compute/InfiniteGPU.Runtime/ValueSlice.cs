namespace InfiniteGPU.Runtime;

/// <summary>Normalized slice of an indexable model attribute. An omitted end differs from -1
/// for negative strides. Clamp before multiplying so extreme 64-bit arguments cannot wrap.</summary>
internal readonly record struct ValueSlice(int Start, int Length, int Stride)
{
    internal int At(int index) => Start + index * Stride;

    internal static ValueSlice Create(int size, long? start, long? end, long step)
    {
        if (step == 0) throw new NotSupportedException("A slice requires a nonzero stride.");
        int stride = (int)Math.Clamp(step, -size - 1, size + 1);
        int first = Limit(start, stride < 0 ? size - 1 : 0);
        int last = Limit(end, stride < 0 ? -1 : size);
        int distance = stride < 0 ? first - last : last - first;
        return new(first, distance <= 0 ? 0 : 1 + (distance - 1) / Math.Abs(stride), stride);

        int Limit(long? value, int fallback)
        {
            if (value is not { } index) return fallback;
            if (index < 0) index += size;
            return (int)(stride < 0 ? Math.Clamp(index, -1, size - 1) : Math.Clamp(index, 0, size));
        }
    }
}
