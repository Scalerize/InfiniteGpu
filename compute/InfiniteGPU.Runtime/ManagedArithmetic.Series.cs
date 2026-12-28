using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    private static void Series(TensorSeries op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data, TensorSpec output,
        Span<byte> bytes, CancellationToken token)
    {
        var layout = new SeriesLayout(op, inputs);
        if (!output.Matches(layout.Output)) throw Incompatible();
        if (op.Kind == OperationKind.ReduceXor)
        {
            CpuXorReduction.Run(inputs[0], data[0].Span, layout.Reduced, bytes, token);
            return;
        }
        var x = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var y = data.Length >= 2 ? data[1].Span : default;
        var extra = data.Length == 3 ? MemoryMarshal.Cast<byte, float>(data[2].Span) : default;
        var floats = MemoryMarshal.Cast<byte, float>(bytes);
        var indices = MemoryMarshal.Cast<byte, long>(y);
        var longs = MemoryMarshal.Cast<byte, long>(bytes);
        var shape = inputs[0].Dimensions;
        switch (op.Kind)
        {
            case OperationKind.CountNonZero:
                longs.Clear();
                if (longs.Length == 1)
                {
                    for (int i = 0; i < x.Length; i += 32768)
                    {
                        token.ThrowIfCancellationRequested();
                        var block = x.Slice(i, Math.Min(32768, x.Length - i));
                        longs[0] += block.Length - block.Count(0f);
                    }
                    break;
                }
                for (int i = 0; i < x.Length; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (x[i] == 0) continue;
                    int index = i, slot = 0, stride = 1;
                    for (int d = shape.Length - 1; d >= 0; --d)
                    {
                        int n = (int)shape[d];
                        if ((layout.Reduced & 1u << d) == 0)
                        {
                            slot += index % n * stride;
                            stride *= n;
                        }
                        index /= n;
                    }
                    ++longs[slot];
                }
                break;
            case OperationKind.NonZeroStatic:
                longs.Fill(op.Fill);
                for (int i = 0, row = 0; i < x.Length && row < op.Count; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (x[i] == 0) continue;
                    int index = i;
                    for (int d = shape.Length - 1; d >= 0; --d)
                    {
                        longs[row * shape.Length + d] = index % (int)shape[d];
                        index /= (int)shape[d];
                    }
                    ++row;
                }
                break;
            case OperationKind.SumToSize:
                if (floats.Length == x.Length) { x.CopyTo(floats); break; }
                floats.Clear();
                if (floats.Length > 0 && shape.AsSpan().EndsWith(output.Dimensions.AsSpan()))
                {
                    SumLeading(x, floats, token);
                    break;
                }
                for (int i = 0; i < x.Length; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    floats[Offset(i, output, inputs[0])] += x[i];
                }
                break;
            case OperationKind.MaskScale:
                ScaleByMask(x, y, op.Scale, floats, token);
                break;
            case OperationKind.MaskedScatter:
            case OperationKind.MaskedScatterGradient:
                bool adjoint = op.Kind == OperationKind.MaskedScatterGradient;
                if (adjoint) floats.Clear();
                int selected = 0;
                for (int i = 0; i < x.Length; ++i)
                {
                    if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                    if (y[i] == 0)
                    {
                        if (!adjoint) floats[i] = op.Variant ? 0f : x[i];
                        continue;
                    }
                    if (selected >= (adjoint ? floats.Length : extra.Length)) throw Incompatible();
                    if (adjoint) floats[selected++] = x[i];
                    else floats[i] = extra[selected++];
                }
                break;
            case OperationKind.TakeFlat:
            case OperationKind.PutFlat:
                if (op.Kind == OperationKind.PutFlat) x.CopyTo(floats);
                for (int i = 0; i < indices.Length; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    long raw = indices[i];
                    if (raw < -x.Length || raw >= x.Length) throw Incompatible();
                    int slot = (int)(raw < 0 ? x.Length + raw : raw);
                    if (op.Kind == OperationKind.TakeFlat) floats[i] = x[slot];
                    else if (op.Variant) floats[slot] += extra[i];
                    else floats[slot] = extra[i];
                }
                break;
            case OperationKind.ValueSelectionGradient:
                floats.Clear();
                for (int i = 0; i < x.Length; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    if ((ulong)indices[i] >= (ulong)layout.Length) throw Incompatible();
                    int j = AxisBase(i, layout.Length, layout.Inner);
                    floats[j + (int)indices[i] * layout.Inner] = x[i];
                }
                break;
            default:
                Lines(op, layout, x, MemoryMarshal.Cast<byte, float>(y), extra, floats, token);
                break;
        }
        token.ThrowIfCancellationRequested();
    }

    private static int AxisBase(int line, int length, int inner) => line / inner * length * inner + line % inner;

    private static void Lines(TensorSeries op, SeriesLayout layout, ReadOnlySpan<float> x,
        ReadOnlySpan<float> y, ReadOnlySpan<float> z, Span<float> dst, CancellationToken token)
    {
        int length = layout.Length, inner = layout.Inner;
        if (op.Kind == OperationKind.Difference && op.Count == 1)
        {
            FirstDifference(x, dst, length, inner, token);
            return;
        }
        int rows = x.Length / length;
        int target = dst.Length / rows;
        // A shrinking in-place stencil uses one register per degree, independent of the tensor size.
        Span<float> previous = stackalloc float[16];
        for (int row = 0; row < rows; ++row)
        {
            if ((row & 255) == 0) token.ThrowIfCancellationRequested();
            int origin = AxisBase(row, length, inner);
            int start = AxisBase(row, target, inner);
            if (op.Kind == OperationKind.CumProdGradient)
            {
                // Reverse-mode recurrence through prefix products. This avoids division at zeros.
                float carry = x[origin + (length - 1) * inner];
                for (int i = length - 1; i >= 0; --i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    int p = origin + i * inner;
                    dst[p] = i == 0 ? carry : carry * z[p - inner];
                    if (i != 0) carry = x[p - inner] + carry * y[p];
                }
                continue;
            }

            float running = op.Kind == OperationKind.LogCumSumExp ? float.NegativeInfinity : 0;
            for (int i = 0; i < length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                int p = origin + i * inner;
                float sample = x[p];
                switch (op.Kind)
                {
                    case OperationKind.LogCumSumExp:
                        var top = MathF.Max(running, sample);
                        running = float.IsInfinity(top) ? top :
                            top + float.LogP1(MathF.Exp(-MathF.Abs(running - sample)));
                        dst[p] = running;
                        break;
                    case OperationKind.Difference:
                        for (int k = 0; k < op.Count && k <= i; ++k)
                        {
                            float prev = i == k ? 0 : previous[k];
                            previous[k] = sample;
                            if (k == i) break;
                            sample -= prev;
                        }
                        if (i >= op.Count) dst[start + (i - (int)op.Count) * inner] = sample;
                        break;
                    case OperationKind.CumTrapezoid:
                    case OperationKind.Trapezoid:
                        if (i == 0) break;
                        float step = !op.Variant ? op.Scale :
                            y.Length == length ? y[i] - y[i - 1] : y[p] - y[p - inner];
                        running += .5f * (sample + x[p - inner]) * step;
                        if (op.Kind == OperationKind.CumTrapezoid) dst[start + (i - 1) * inner] = running;
                        break;
                    default: throw Incompatible();
                }
            }
            if (op.Kind == OperationKind.Trapezoid) dst[row] = running;
        }
    }
}
