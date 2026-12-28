using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class FourierKernel
{
    internal static void Run(FourierTransform transform, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Memory<byte> result, CancellationToken token)
    {
        if (inputs.Length != 1) throw new InvalidDataException("A single Fourier source is required.");
        var layout = new FourierLayout(transform, inputs[0]);
        if (!output.Matches(layout.Output)) throw new InvalidDataException("Invalid Fourier output layout.");
        var values = new Complex[layout.Length];
        var line = new Complex[layout.MaxLine];
        var x = new Complex[layout.Convolution];
        var y = new Complex[layout.Convolution];
        var input = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var shape = inputs[0].Dimensions.AsSpan();
        bool complex = inputs[0].Type == ScalarType.Complex64;
        int last = transform.Axes[^1];
        for (int i = 0; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int address = 0, stride = 1, rem = i;
            for (int d = shape.Length - 1; d >= 0; --d)
            {
                int coordinate = rem % layout.Shape[d];
                if (coordinate >= shape[d] || transform.Spectrum == Spectrum.Real &&
                    d == last && coordinate > layout.Shape[d] / 2)
                {
                    address = -1;
                    break;
                }
                address += stride * coordinate;
                stride *= (int)shape[d];
                rem /= layout.Shape[d];
            }
            if (address >= 0)
                values[i] = complex ? new(input[address * 2], input[address * 2 + 1]) : new(input[address], 0);
        }

        for (int index = 0; index < transform.Axes.Length; ++index)
        {
            int axis = transform.Axes[index], n = layout.Shape[axis];
            bool kernelReady = false;
            int stride = 1;
            for (int d = axis + 1; d < shape.Length; ++d) stride *= layout.Shape[d];
            for (int offset = 0; offset < values.Length; offset += n * stride)
                for (int j = 0; j < stride; ++j)
                {
                    token.ThrowIfCancellationRequested();
                    int origin = offset + j;
                    for (int k = 0; k < n; ++k) line[k] = values[origin + k * stride];
                    if (transform.Spectrum == Spectrum.Shift)
                    {
                        int shift = transform.Inverse ? (n + 1) / 2 : n / 2;
                        for (int k = 0; k < n; ++k) values[origin + ((k + shift) % n) * stride] = line[k];
                        continue;
                    }
                    // Other axes have already been transformed. Conjugate completion is now local to this line.
                    if (transform.Spectrum == Spectrum.Real && axis == last)
                        for (int k = n / 2 + 1; k < n; ++k) line[k] = Complex.Conjugate(line[n - k]);
                    TransformLine(line.AsSpan(0, n), transform.Inverse, x, y, kernelReady, token);
                    kernelReady = true;
                    for (int k = 0; k < n; ++k) values[origin + k * stride] = line[k];
                }
        }
        var target = MemoryMarshal.Cast<byte, float>(result.Span);
        int indexOut = 0;
        int tail = 1;
        for (int axis = last + 1; axis < layout.Shape.Length; ++axis) tail *= layout.Shape[axis];
        for (int i = 0; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (transform.Spectrum == Spectrum.Half && i / tail % layout.Shape[last] > layout.Shape[last] / 2) continue;
            target[indexOut++] = (float)(values[i].Real / layout.Divisor);
            if (output.Type == ScalarType.Complex64) target[indexOut++] = (float)(values[i].Imaginary / layout.Divisor);
        }
    }

    private static void TransformLine(Span<Complex> line, bool inverse, Span<Complex> x, Span<Complex> y,
        bool kernelReady, CancellationToken token)
    {
        if (BitOperations.IsPow2(line.Length)) RadixTwo(line, inverse, token);
        else Chirp(line, inverse, x, y, kernelReady, token);
    }

    private static void RadixTwo(Span<Complex> data, bool inverse, CancellationToken token)
    {
        for (int i = 1, j = 0; i < data.Length; ++i)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            int bit = data.Length >> 1;
            while ((j & bit) != 0) { j ^= bit; bit >>= 1; }
            j ^= bit;
            if (i < j) (data[i], data[j]) = (data[j], data[i]);
        }
        for (int width = 2; width <= data.Length; width <<= 1)
        {
            token.ThrowIfCancellationRequested();
            var root = Complex.FromPolarCoordinates(1, (inverse ? Math.Tau : -Math.Tau) / width);
            for (int offset = 0; offset < data.Length; offset += width)
            {
                var factor = Complex.One;
                for (int i = offset; i < offset + width / 2; ++i)
                {
                    if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                    int j = i + width / 2;
                    var term = factor * data[j];
                    data[j] = data[i] - term;
                    data[i] += term;
                    factor *= root;
                }
            }
        }
    }

    // Bluestein reduces arbitrary lengths to a bounded, zero-padded power-of-two convolution.
    // The frequency-domain filter depends only on the line length and direction.
    // Reuse it for this axis or frame batch only. It never leaves this invocation.
    private static void Chirp(Span<Complex> data, bool inverse, Span<Complex> x, Span<Complex> y,
        bool kernelReady, CancellationToken token)
    {
        int n = data.Length;
        int m = (int)BitOperations.RoundUpToPowerOf2((uint)(2 * n - 1));
        x = x[..m];
        y = y[..m];
        x[n..].Clear();
        if (!kernelReady) y[n..(m - n + 1)].Clear();
        double angle = (inverse ? Math.PI : -Math.PI) / n;
        for (int i = 0; i < n; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var phase = Complex.FromPolarCoordinates(1, angle * ((long)i * i % (2 * n)));
            x[i] = data[i] * phase;
            // This input is private scratch. Remember the phase for the output
            // multiply, avoiding a second trigonometric pass or a third array.
            data[i] = phase;
            if (kernelReady) continue;
            y[i] = Complex.Conjugate(phase);
            if (i != 0) y[m - i] = y[i];
        }
        RadixTwo(x, false, token);
        if (!kernelReady) RadixTwo(y, false, token);
        for (int i = 0; i < m; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            x[i] *= y[i];
        }
        RadixTwo(x, true, token);
        for (int i = 0; i < n; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            data[i] = x[i] * data[i] / m;
        }
    }
}
