using System.Numerics;
using System.Numerics.Tensors;
using CommunityToolkit.HighPerformance;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    private static void RunSegments(SegmentReduction op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Span<byte> bytes, CancellationToken token)
    {
        var shape = new SegmentLayout(op, inputs);
        if (!output.Matches(shape.Output)) throw Incompatible();
        var lengths = MemoryMarshal.Cast<byte, long>(data[^1].Span);
        var values = Floats(data[^2]);
        var destination = MemoryMarshal.Cast<byte, float>(bytes);
        var seeds = op.Gradient ? Floats(data[0]) : default;
        var reduced = op.Gradient ? Floats(data[1]) : default;
        int width = shape.Width;
        int offset = 0;
        for (int batch = 0; batch < shape.Batches; ++batch)
        {
            int remaining = shape.Rows;
            for (int s = 0; s < shape.Segments; ++s)
            {
                token.ThrowIfCancellationRequested();
                int index = batch * shape.Segments + s;
                if ((ulong)lengths[index] > (ulong)remaining) throw Incompatible();
                int count = (int)lengths[index];
                int elements = count * width;
                var source = values.Slice(offset, elements);
                if (op.Gradient)
                    SegmentCotangent(op, source, reduced.Slice(index * width, width),
                        seeds.Slice(index * width, width), destination.Slice(offset, elements), count, token);
                else
                    SegmentForward(op, source, destination.Slice(index * width, width), count, token);
                remaining -= count;
                offset += elements;
            }
            if (remaining != 0) throw Incompatible();
        }
    }

    private static void SegmentForward(SegmentReduction op, ReadOnlySpan<float> input, Span<float> dst, int rows,
        CancellationToken token)
    {
        dst.Fill(op.Initial ?? op.Method switch
        {
            SegmentMethod.Product => 1f,
            SegmentMethod.Minimum => float.PositiveInfinity,
            SegmentMethod.Maximum => float.NegativeInfinity,
            SegmentMethod.Mean when rows == 0 => float.NaN,
            _ => 0f
        });
        // Preserve the accumulation order across rows. The independent features
        // inside each row can be vectorized without changing rounding or ties.
        if (rows == 0) return;
        var features = input.AsSpan2D(rows, dst.Length);
        for (int index = 0; index < rows; ++index)
        {
            token.ThrowIfCancellationRequested();
            var row = features.GetRowSpan(index);
            switch (op.Method)
            {
                case SegmentMethod.Sum:
                case SegmentMethod.Mean:
                    TensorPrimitives.Add(dst, row, dst);
                    break;
                case SegmentMethod.Product:
                    TensorPrimitives.Multiply(dst, row, dst);
                    break;
                default:
                    bool minimum = op.Method == SegmentMethod.Minimum;
                    int i = 0;
                    if (Vector.IsHardwareAccelerated)
                        for (; i <= row.Length - Vector<float>.Count; i += Vector<float>.Count)
                        {
                            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                            var incoming = new Vector<float>(row[i..]);
                            var retained = new Vector<float>(dst[i..]);
                            // Equal signed zeros retain the earlier lane. A new
                            // NaN replaces even an earlier NaN with its payload.
                            var better = minimum ? Vector.LessThan(incoming, retained) :
                                Vector.GreaterThan(incoming, retained);
                            var choose = better | ~Vector.Equals(incoming, incoming);
                            Vector.ConditionalSelect(choose, incoming, retained).CopyTo(dst[i..]);
                        }
                    for (; i < row.Length; ++i)
                        if (float.IsNaN(row[i]) || (minimum ? row[i] < dst[i] : row[i] > dst[i]))
                            dst[i] = row[i];
                    break;
            }
        }
        if (op.Method == SegmentMethod.Mean && rows != 0) TensorPrimitives.Divide(dst, (float)rows, dst);
    }

    private static void SegmentCotangent(SegmentReduction op, ReadOnlySpan<float> values, ReadOnlySpan<float> output,
        ReadOnlySpan<float> gradient, Span<float> dst, int rows, CancellationToken token)
    {
        if (rows == 0) return;
        int width = gradient.Length;
        if (op.Method is SegmentMethod.Sum or SegmentMethod.Mean)
        {
            if (op.Method == SegmentMethod.Sum) gradient.CopyTo(dst);
            else TensorPrimitives.Divide(gradient, (float)rows, dst[..width]);
            // Grow a periodic prefix so even narrow features use
            // vectorized copies. Limit each copy to preserve cancellation.
            for (int written = width; written < dst.Length;)
            {
                token.ThrowIfCancellationRequested();
                int offset = written % width;
                int block = Math.Min(16384, Math.Min(written - offset, dst.Length - written));
                dst.Slice(offset, block).CopyTo(dst[written..]);
                written += block;
            }
            return;
        }
        for (int feature = 0; feature < width; ++feature)
        {
            token.ThrowIfCancellationRequested();
            float seed = gradient[feature];
            if (op.Method == SegmentMethod.Product)
            {
                for (int i = feature; i < values.Length; i += width)
                {
                    if (values[i] == 0 || float.IsNaN(values[i]))
                    {
                        float product = op.Initial ?? 1f;
                        for (int j = feature; j < values.Length; j += width)
                            if (j != i) product *= values[j];
                        dst[i] = seed * product;
                    }
                    else dst[i] = seed * output[feature] / values[i];
                }
                continue;
            }

            // Match the pinned ATen CPU kernel. Its extremum tie division
            // applies to positive cotangents only, including repeated NaNs.
            int ties = 0;
            for (int i = feature; i < values.Length; i += width)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                bool chosen = float.IsNaN(values[i]) || values[i] == output[feature];
                dst[i] = chosen ? seed : 0;
                if (chosen) ++ties;
            }
            if (ties >= 2 && seed > 0)
                for (int i = feature; i < values.Length; i += width)
                    if (dst[i] > 0) dst[i] /= ties;
        }
    }

    private static void Renormalize(EmbeddingRenorm op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Span<byte> bytes, CancellationToken token)
    {
        var shape = new EmbeddingRenormLayout(inputs[0], inputs[1]);
        if (!shape.Output.Matches(output)) throw Incompatible();
        var rows = MemoryMarshal.Cast<byte, long>(data[1].Span);
        var observed = new byte[shape.Workspace];
        data[0].Span.CopyTo(bytes);
        var weights = MemoryMarshal.Cast<byte, float>(bytes);
        for (int i = 0; i < rows.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            if ((ulong)rows[i] >= (ulong)shape.Rows) throw Incompatible();
            int id = (int)rows[i];
            ref byte flags = ref observed[id >> 3];
            byte bit = (byte)(1 << (id & 7));
            if ((flags & bit) != 0) continue;
            flags |= bit;
            var row = weights.Slice(id * shape.Width, shape.Width);
            double norm = MathF.Sqrt(TensorPrimitives.Dot(row, row));
            if (norm > op.MaxNorm)
                TensorPrimitives.Multiply(row, (float)(op.MaxNorm / (norm + 1e-7)), row);
        }
    }
}
