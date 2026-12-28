using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class FourierKernel
{
    internal static void Run(WindowedFourier op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data, TensorSpec output,
        Memory<byte> result, CancellationToken token)
    {
        var layout = new WindowedLayout(op, inputs);
        if (!output.Matches(layout.Output)) throw new InvalidDataException("Invalid windowed Fourier result.");
        var line = new Complex[op.Length];
        var x = new Complex[layout.Line.Convolution];
        var y = new Complex[layout.Line.Convolution];
        var envelope = new float[layout.Covered];
        var window = op.Window ? MemoryMarshal.Cast<byte, float>(data[1].Span) : default;
        var source = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var target = MemoryMarshal.Cast<byte, float>(result.Span);
        int start = (op.Length - op.Width) / 2;
        double divisor = layout.Line.Divisor;
        if (op.Inverse) target.Clear();
        for (int batch = 0; batch < layout.Batch; ++batch)
        {
            int signal = batch * layout.Samples;
            for (int frame = 0; frame < layout.Frames; ++frame)
            {
                token.ThrowIfCancellationRequested();
                int offset = frame * op.Hop - layout.Trim;
                int origin = batch * layout.Bins * layout.Frames + frame;
                bool kernelReady = batch != 0 || frame != 0;
                if (!op.Inverse)
                {
                    line.AsSpan(0, start).Clear();
                    line.AsSpan(start + op.Width).Clear();
                    for (int i = 0; i < op.Width; ++i)
                    {
                        if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                        int at = offset + start + i;
                        if (at < 0) at = -at;
                        else if (at >= layout.Samples) at = 2 * (layout.Samples - 1) - at;
                        float value = source[signal + at] * (op.Window ? window[i] : 1f);
                        line[start + i] = new(value, 0);
                    }
                    TransformLine(line, false, x, y, kernelReady, token);
                    for (int k = 0; k < layout.Bins; ++k)
                    {
                        if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
                        int at = 2 * (origin + k * layout.Frames);
                        target[at] = (float)(line[k].Real / divisor);
                        target[at + 1] = (float)(line[k].Imaginary / divisor);
                    }
                    continue;
                }

                // A real ISTFT consumes the nonnegative frequencies, including
                // for a full spectrum. Rebuild the Hermitian tail in place.
                for (int k = 0; k < op.Length; ++k)
                {
                    if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (k > op.Length / 2) line[k] = Complex.Conjugate(line[op.Length - k]);
                    else
                    {
                        int at = 2 * (origin + k * layout.Frames);
                        line[k] = new(source[at], source[at + 1]);
                    }
                }
                TransformLine(line, true, x, y, kernelReady, token);
                for (int i = 0; i < op.Width; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    int at = offset + start + i;
                    if ((uint)at >= (uint)layout.Covered) continue;
                    float weight = op.Window ? window[i] : 1f;
                    if (batch == 0) envelope[at] += weight * weight;
                    target[signal + at] += weight * (float)(line[start + i].Real / divisor);
                }
            }

            // Reject zero overlap on every requested sample actually covered.
            // Length beyond the last frame is explicit zero padding.
            if (op.Inverse && batch == 0)
                for (int i = 0; i < envelope.Length; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (!(envelope[i] >= 1e-11f) || !float.IsFinite(envelope[i]))
                        throw new InvalidDataException("The window cannot reconstruct the requested samples.");
                }
            for (int first = 0; first < layout.Covered; first += 4096)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(4096, layout.Covered - first);
                var part = target.Slice(signal + first, count);
                TensorPrimitives.Divide(part, envelope.AsSpan(first, count), part);
            }
        }
    }
}
