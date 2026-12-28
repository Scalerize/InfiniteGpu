using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Separable image sampling on bounded dyadic grids. The same coefficient tables
/// serve the forward pass and its transpose, including renormalization at image edges.</summary>
public sealed record FilteredResize : ResizeOperation
{
    public const int Limit = 8192;
    public ImmutableArray<long> Source { get; }
    public bool Antialias => Sampling is ResizeSampling.AntialiasBilinear or ResizeSampling.AntialiasBicubic;
    public bool Cubic => Sampling != ResizeSampling.AntialiasBilinear;
    public bool Aligned => Sampling == ResizeSampling.BicubicAligned;

    public FilteredResize(ResizeSampling sampling, ReadOnlySpan<long> source, ReadOnlySpan<long> size)
        : base(sampling, 4, size, true, [2, 3])
    {
        if (sampling is < ResizeSampling.BicubicHalfPixel or > ResizeSampling.AntialiasBicubic ||
            source.Length != 4 || source.ContainsAnyExceptInRange(1L, 1L << 20))
            throw new InvalidDataException("A filtered image must be a non-empty NCHW tensor.");
        Source = [.. source];
        for (int i = 0; i < 2; i++)
        {
            long a = source[i + 2], b = size[i];
            if (a > Limit || b > Limit) throw new InvalidDataException("Filtered image exceeds the spatial limit.");
            if (a == b) continue;
            if (Aligned && (a == 1 || b == 1))
                throw new NotSupportedException("Aligned bicubic resampling requires two points per active axis.");
            if (Aligned) { --a; --b; }
            long small = Math.Min(a, b), large = Math.Max(a, b);
            if (large % small != 0 || large / small is not (2 or 4 or 8 or 16))
                throw new NotSupportedException("Filtered resampling requires bounded dyadic factors.");
        }
    }

    public int Taps(int axis, bool transpose)
    {
        long a = Source[axis], b = Parameters[axis - 2];
        if (a == b) return 1;
        if (Aligned) { --a; --b; }
        long ratio = transpose ? Math.Max(1L, b / a) : Antialias ? Math.Max(1L, a / b) : 1;
        // Upsampling by r scatters up to 4r taps into an interior source pixel.
        // Half-pixel clamping adds r/2 repeated taps at each edge. With aligned
        // corners the last pixel gets at most 3r + 3, also bounded by 9r/2 for r >= 2.
        if (transpose && !Antialias && b > a)
            return checked((int)(9 * ratio / 2));
        return checked((int)(ratio * (Cubic ? 4 : 2)));
    }

    public (long Workspace, long Work) Cost(int inputBytes, bool transpose)
    {
        long bytes = inputBytes, workspace = 0, work = 0, tables = 0;
        checked
        {
            for (int axis = 3; axis >= 2; --axis)
            {
                long from = Source[axis], to = Parameters[axis - 2];
                if (from == to) continue;
                if (transpose) (from, to) = (to, from);
                int width = Taps(axis, transpose);
                tables += to * width * (sizeof(long) + sizeof(float) + 1) + sizeof(long) + sizeof(float);
                bytes = bytes / from * to;
                long gathered = width * bytes;
                if (gathered > int.MaxValue || tables > 2L << 20)
                    throw new InvalidDataException("Filtered sampling exceeds the table or tensor limit.");
                // Three gathered-size buffers for samples, products, masks applied, plus the reduced tensor.
                workspace += 3 * gathered + bytes;
                work += gathered;
            }
        }
        return work == 0 ? (0, bytes / sizeof(float)) : (workspace - bytes + tables, work);
    }

    /// <summary>Fill a table in output-major order. Transposing exchanges the row and
    /// sample indices. Keeping repeated clamped taps preserves boundary contributions.</summary>
    public void Fill(int axis, bool transpose, long[] positions, float[] weights, byte[] active, CancellationToken token)
    {
        if (axis is not (2 or 3)) throw new ArgumentOutOfRangeException(nameof(axis));
        int from = (int)Source[axis], to = (int)Parameters[axis - 2];
        int rows = transpose ? from : to, width = Taps(axis, transpose);
        if (from == to || positions.Length != rows * width || weights.Length != positions.Length ||
            active.Length != positions.Length) throw new InvalidDataException("Incorrect interpolation table size.");
        var used = new int[rows];
        float ratio = Aligned ? (float)(from - 1) / (to - 1) : (float)from / to;
        float radius = Antialias ? Math.Max(1f, ratio) : 1;
        int support = (int)radius * (Cubic ? 2 : 1);
        Span<float> window = stackalloc float[64];
        for (int destination = 0; destination < to; ++destination)
        {
            if ((destination & 127) == 0) token.ThrowIfCancellationRequested();
            float coordinate = Aligned ? destination * ratio : (destination + .5f) * ratio - .5f;
            int first = (int)MathF.Floor(coordinate) - support + 1;
            int limit = first + 2 * support;
            if (Antialias)
            {
                first = Math.Max(0, first);
                limit = Math.Min(from, limit);
            }
            float total = 0;
            for (int sample = first; sample < limit; ++sample)
            {
                float distance = Math.Abs(sample - coordinate) / radius;
                float weight = Cubic ? Kernel(distance, Antialias ? -.5f : -.75f) : Math.Max(0, 1 - distance);
                window[sample - first] = weight;
                total += weight;
            }
            if (total <= 0) throw new InvalidDataException("Empty filter window.");
            for (int sample = first; sample < limit; ++sample)
            {
                int source = Math.Clamp(sample, 0, from - 1);
                int row = transpose ? source : destination;
                if (used[row] >= width) throw new InvalidDataException("Interpolation tap count exceeded.");
                int cell = row * width + used[row]++;
                positions[cell] = transpose ? destination : source;
                float value = window[sample - first];
                weights[cell] = Antialias ? value / total : value;
                active[cell] = 1;
            }
        }

        static float Kernel(float d, float alpha) => d < 1
            ? 1 + d * d * ((alpha + 2) * d - alpha - 3)
            : d < 2 ? alpha * (d - 1) * (d - 2) * (d - 2) : 0;
    }
}
