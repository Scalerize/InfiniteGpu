using System.Buffers;
using System.Runtime.CompilerServices;

namespace InfiniteGPU.Media;

/// <summary>Separable, antialiased resampling in the source byte domain. Only the active filter rows are cached.</summary>
internal static class ImageFilters
{
    private const int FractionBits = 22;
    private const int Unit = 1 << FractionBits;
    private readonly record struct Kernel(int First, int[] Coefficients);

    internal static void Resize(RgbaImage source, int width, int height, int method, Span<byte> buffer,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RgbaImage.Area(width, height, 4, buffer.Length);
        if (source.Width == 0 || method == 0 || source.Pixels.Overlaps(buffer))
            throw new InvalidDataException("Invalid source, resampling filter or overlapping frame buffers.");
        var horizontal = Weights(source.Width, width, method, ct);
        var vertical = Weights(source.Height, height, method, ct);
        int lines = vertical.Max(filter => filter.Coefficients.Length);
        int stride = width * 4;
        byte[] ring = ArrayPool<byte>.Shared.Rent(checked(lines * stride));
        try
        {
            int next = 0;
            for (int y = 0; y < height; ++y)
            {
                ct.ThrowIfCancellationRequested();
                var filter = vertical[y];
                int end = filter.First + filter.Coefficients.Length;
                next = Math.Max(next, filter.First);
                while (next < end)
                {
                    ct.ThrowIfCancellationRequested();
                    var src = source.Row(next);
                    var row = ring.AsSpan(next % lines * stride, stride);
                    for (int x = 0; x < horizontal.Length; x++)
                    {
                        var tap = horizontal[x];
                        int pos = 4 * tap.First;
                        int r = Unit / 2, g = r, b = r;
                        foreach (int weight in tap.Coefficients)
                        {
                            r += src[pos] * weight;
                            g += src[pos + 1] * weight;
                            b += src[pos + 2] * weight;
                            pos += 4;
                        }
                        int dst = 4 * x;
                        row[dst] = Channel(r);
                        row[dst + 1] = Channel(g);
                        row[dst + 2] = Channel(b);
                        row[dst + 3] = 255;
                    }
                    next++;
                }

                var output = buffer.Slice(y * stride, stride);
                if (filter.Coefficients.Length == 1)
                {
                    ring.AsSpan(filter.First % lines * stride, stride).CopyTo(output);
                    continue;
                }
                for (int x = 0; x < stride; x += 4)
                {
                    int r = Unit / 2, g = r, b = r;
                    int start = filter.First % lines * stride;
                    foreach (int weight in filter.Coefficients)
                    {
                        r += ring[start + x] * weight;
                        g += ring[start + x + 1] * weight;
                        b += ring[start + x + 2] * weight;
                        start += stride;
                        if (start == lines * stride) start = 0;
                    }
                    output[x] = Channel(r);
                    output[x + 1] = Channel(g);
                    output[x + 2] = Channel(b);
                    output[x + 3] = 255;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(ring, clearArray: true); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Channel(int sum) => (byte)Math.Clamp(sum >> FractionBits, 0, 255);

    private static Kernel[] Weights(int input, int output, int method, CancellationToken ct)
    {
        double ratio = (double)input / output;
        double scale = Math.Max(1, ratio);
        double radius = scale * (method switch { 1 => 3, 2 => 1, _ => 2 });
        var filters = new Kernel[output];
        for (int i = 0; i < output; ++i)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            double center = (i + .5) * ratio;
            int first = Math.Max(0, (int)(center - radius + .5));
            int end = Math.Min(input, (int)(center + radius + .5));
            if (end <= first) throw new InvalidDataException("Invalid image filter window.");
            int[] taps = new int[end - first];
            double norm = 0;
            for (int j = first; j < end; j++) norm += Coefficient(Math.Abs(j + .5 - center) / scale, method);
            for (int j = first; j < end; j++)
            {
                double coefficient = Coefficient(Math.Abs(j + .5 - center) / scale, method);
                taps[j - first] = checked((int)Math.Round(Unit * coefficient / norm, MidpointRounding.AwayFromZero));
            }
            filters[i] = new(first, taps);
        }
        return filters;
    }

    private static double Coefficient(double x, int method)
    {
        static double Sinc(double a) => a == 0 ? 1 : Math.Sin(Math.PI * a) / (Math.PI * a);
        return method switch
        {
            1 => x < 3 ? Sinc(x) * Sinc(x / 3) : 0,
            2 => Math.Max(1 - x, 0),
            _ when x < 1 => 1 + x * x * (1.5 * x - 2.5),
            _ when x < 2 => -.5 * (x - 1) * (x - 2) * (x - 2),
            _ => 0
        };
    }
}
