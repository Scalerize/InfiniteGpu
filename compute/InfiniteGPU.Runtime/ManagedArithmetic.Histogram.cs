using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    internal static void AccumulateHistogram(Histogram op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Span<byte> bytes, CancellationToken token, ReadOnlySpan<byte[]> followingEdges = default)
    {
        var layout = new HistogramLayout(op, inputs);
        if (!output.Matches(layout.Output)) throw Incompatible();
        ReadOnlySpan<float> weights = op.Weighted ? Floats(data[^1]) : default;
        if (op.Method == HistogramMethod.Counts)
        {
            var indices = MemoryMarshal.Cast<byte, long>(data[0].Span);
            // Validate every index before touching the destination. The BCL
            // selects the widest supported vector for the contiguous search.
            for (int i = 0; i < indices.Length; i += 4096)
            {
                token.ThrowIfCancellationRequested();
                if (indices.Slice(i, Math.Min(indices.Length - i, 4096))
                    .ContainsAnyExceptInRange(0L, op.Bins[0] - 1)) throw Incompatible();
            }
            bytes.Clear();
            if (op.Weighted)
            {
                var counts = MemoryMarshal.Cast<byte, float>(bytes);
                for (int i = 0; i < indices.Length; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    counts[(int)indices[i]] += weights[i];
                }
            }
            else
            {
                var counts = MemoryMarshal.Cast<byte, long>(bytes);
                for (int i = 0; i < indices.Length; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    ++counts[(int)indices[i]];
                }
            }
            return;
        }

        int axes = op.Dimensions;
        var samples = Floats(data[0]);
        var destination = MemoryMarshal.Cast<byte, float>(bytes);
        Span<BinAxis> grid = stackalloc BinAxis[8];
        if (followingEdges.Length > axes - op.EdgeAxis - 1) throw Incompatible();
        Span<float> minima = stackalloc float[8], maxima = stackalloc float[8];
        if (axes > 1 && op.Method == HistogramMethod.Uniform)
            ColumnRanges(samples, axes, minima, maxima, token);
        for (int axis = 0; axis < axes; ++axis)
        {
            token.ThrowIfCancellationRequested();
            int bins = (int)op.Bins[axis];
            var boundaries = op.Method == HistogramMethod.Explicit ? Floats(data[1 + axis]) : default;
            float lower = op.Minimum, upper = op.Maximum;
            if (!boundaries.IsEmpty)
                (lower, upper) = (boundaries[0], boundaries[^1]);
            else if (lower == upper)
            {
                (lower, upper) = axes == 1 ? Extrema(samples, token) : (minima[axis], maxima[axis]);
                if (lower == upper)
                {
                    if (op.Method == HistogramMethod.Legacy)
                    {
                        lower = Math.Min(lower - 1f, MathF.BitDecrement(lower));
                        upper = Math.Max(upper + 1f, MathF.BitIncrement(upper));
                    }
                    else
                    {
                        lower -= .5f;
                        upper += .5f;
                    }
                }
            }
            if (!float.IsFinite(lower) || !float.IsFinite(upper) || !(lower < upper) ||
                !float.IsFinite(upper - lower)) throw Incompatible();
            var value = new BinAxis(lower, upper, bins);
            if (op.Method != HistogramMethod.Legacy)
            {
                float previous = lower;
                for (int b = 1; b <= bins; ++b)
                {
                    if ((b & 4095) == 0) token.ThrowIfCancellationRequested();
                    float next = value.Edge(b, boundaries);
                    if (!(next > previous)) throw Incompatible();
                    previous = next;
                }
            }
            grid[axis] = value;
        }

        // Adjacent edges of the same call share extrema and validation.
        // A region cut can begin at any axis, with or without the histogram.
        for (int port = op.EdgeAxis >= 0 ? -1 : 0; port < followingEdges.Length; ++port)
        {
            int axis = op.EdgeAxis + port + 1;
            var edges = port < 0 ? destination : MemoryMarshal.Cast<byte, float>(followingEdges[port].AsSpan());
            if (edges.Length != grid[axis].Bins + 1) throw Incompatible();
            var boundaries = op.Method == HistogramMethod.Explicit ? Floats(data[1 + axis]) : default;
            if (!boundaries.IsEmpty)
            {
                boundaries.CopyTo(edges);
                continue;
            }
            for (int i = 0; i < edges.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                edges[i] = grid[axis].Edge(i, default);
            }
        }
        if (op.EdgeAxis >= 0) return;

        destination.Clear();
        for (int i = 0; i < layout.Samples; ++i)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            int slot = 0;
            for (int axis = 0; axis < axes; ++axis)
            {
                float x = samples[i * axes + axis];
                var boundaries = op.Method == HistogramMethod.Explicit ? Floats(data[1 + axis]) : default;
                int index = grid[axis].Bin(x, boundaries, op.Method == HistogramMethod.Legacy);
                if (index < 0) { slot = -1; break; }
                slot = slot * grid[axis].Bins + index;
            }
            if (slot >= 0) destination[slot] += weights.IsEmpty ? 1f : weights[i];
        }
        if (!op.Density) return;
        float sum = 0;
        for (int i = 0; i < destination.Length; i += 16384)
        {
            token.ThrowIfCancellationRequested();
            var block = destination.Slice(i, Math.Min(destination.Length - i, 16384));
            sum += TensorPrimitives.Sum<float>(block);
        }
        int stride = destination.Length;
        for (int axis = 0; axis < axes; ++axis)
        {
            var boundaries = op.Method == HistogramMethod.Explicit ? Floats(data[1 + axis]) : default;
            stride /= grid[axis].Bins;
            // Keep the original division order. One width is shared by the
            // entire contiguous slab and the index rolls over without modulo.
            int bin = 0;
            for (int i = 0, index = 0; i < destination.Length; i += stride, ++index)
            {
                if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
                float width = grid[axis].Edge(bin + 1, boundaries) - grid[axis].Edge(bin, boundaries);
                if (++bin == grid[axis].Bins) bin = 0;
                if (stride == 1)
                {
                    if (axis == 0) destination[i] /= sum;
                    destination[i] /= width;
                    continue;
                }
                for (int offset = 0; offset < stride; offset += 16384)
                {
                    token.ThrowIfCancellationRequested();
                    var slab = destination.Slice(i + offset, Math.Min(stride - offset, 16384));
                    if (axis == 0) TensorPrimitives.Divide(slab, sum, slab);
                    TensorPrimitives.Divide(slab, width, slab);
                }
            }
        }

        static ReadOnlySpan<float> Floats(ReadOnlyMemory<byte> data) =>
            MemoryMarshal.Cast<byte, float>(data.Span);
    }

    private static (float, float) Extrema(ReadOnlySpan<float> samples, CancellationToken token)
    {
        float low = float.PositiveInfinity, high = float.NegativeInfinity;
        for (int i = 0; i < samples.Length; i += 16384)
        {
            token.ThrowIfCancellationRequested();
            var block = samples.Slice(i, Math.Min(samples.Length - i, 16384));
            low = MathF.Min(low, TensorPrimitives.Min<float>(block));
            high = MathF.Max(high, TensorPrimitives.Max<float>(block));
        }
        return (low, high);
    }

    internal static void ColumnRanges(ReadOnlySpan<float> samples, int axes, Span<float> minima,
        Span<float> maxima, CancellationToken token)
    {
        if (axes is < 2 or > 8 || samples.Length % axes != 0) throw Incompatible();
        minima[..axes].Fill(float.PositiveInfinity);
        maxima[..axes].Fill(float.NegativeInfinity);
        int offset = 0;
        // A lane always belongs to the same axis. Do not stride over the
        // input once per coordinate or transpose the entire sample matrix.
        if (Vector512.IsHardwareAccelerated && Vector512<float>.Count % axes == 0 &&
            samples.Length >= 2 * Vector512<float>.Count)
        {
            var blocks = MemoryMarshal.Cast<float, Vector512<float>>(samples);
            var low = blocks[0];
            var high = low;
            for (int i = 1; i < blocks.Length; ++i)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                low = Vector512.Min(low, blocks[i]);
                high = Vector512.Max(high, blocks[i]);
            }
            for (int i = 0; i < Vector512<float>.Count; ++i)
            {
                minima[i % axes] = MathF.Min(minima[i % axes], low[i]);
                maxima[i % axes] = MathF.Max(maxima[i % axes], high[i]);
            }
            offset = blocks.Length * Vector512<float>.Count;
        }
        else if (Vector.IsHardwareAccelerated && Vector<float>.Count % axes == 0 &&
            samples.Length >= 2 * Vector<float>.Count)
        {
            var blocks = MemoryMarshal.Cast<float, Vector<float>>(samples);
            var low = blocks[0];
            var high = low;
            for (int i = 1; i < blocks.Length; ++i)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                low = Vector.Min(low, blocks[i]);
                high = Vector.Max(high, blocks[i]);
            }
            for (int i = 0; i < Vector<float>.Count; ++i)
            {
                minima[i % axes] = MathF.Min(minima[i % axes], low[i]);
                maxima[i % axes] = MathF.Max(maxima[i % axes], high[i]);
            }
            offset = blocks.Length * Vector<float>.Count;
        }
        for (; offset < samples.Length; offset += axes)
        {
            if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
            for (int axis = 0; axis < axes; ++axis)
            {
                minima[axis] = MathF.Min(minima[axis], samples[offset + axis]);
                maxima[axis] = MathF.Max(maxima[axis], samples[offset + axis]);
            }
        }
    }

    private readonly record struct BinAxis(float Minimum, float Maximum, int Bins)
    {
        internal float Edge(int index, ReadOnlySpan<float> edges)
        {
            if (!edges.IsEmpty) return edges[index];
            float delta = (Maximum - Minimum) / Bins;
            // Keep both boundaries exact and construct the upper half from the right.
            return index < (Bins + 1) / 2 ? Minimum + delta * index : Maximum - delta * (Bins - index);
        }

        internal int Bin(float value, ReadOnlySpan<float> edges, bool legacy)
        {
            if (!(value >= Minimum && value <= Maximum)) return -1;
            if (legacy)
            {
                float location = (value - Minimum) * Bins / (Maximum - Minimum);
                if (!float.IsFinite(location)) throw Incompatible();
                return Math.Min((int)location, Bins - 1);
            }
            int left = 0, right = Bins;
            while (left + 1 < right)
            {
                int pivot = (left + right) >> 1;
                if (Edge(pivot, edges) <= value) left = pivot;
                else right = pivot;
            }
            return left;
        }
    }
}
