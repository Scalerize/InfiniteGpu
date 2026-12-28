using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Separate image and volume probes, with an independent separable interpolation reference.</summary>
internal readonly record struct GridProbe(int Rank, bool Align, GridInterpolation Method = GridInterpolation.Linear,
    GridPadding Padding = GridPadding.Zeros, bool ReflectFirst = false)
{
    internal static GridProbe Of(PortableOperation op) => op switch
    {
        AffineGrid transform => new(transform.Size.Length, transform.AlignCorners),
        GridSampling sample => new(sample.Rank, sample.AlignCorners, sample.Interpolation, sample.Padding,
            sample.ReflectBeforeRounding),
        _ => throw new ArgumentOutOfRangeException(nameof(op))
    };

    internal static IEnumerable<GridProbe> Cases(OperationKind kind)
    {
        foreach (int rank in new[] { 4, 5 })
        foreach (bool align in new[] { false, true })
        {
            if (kind == OperationKind.AffineGrid)
            {
                yield return new(rank, align);
                continue;
            }

            foreach (var method in Enum.GetValues<GridInterpolation>())
            foreach (var padding in Enum.GetValues<GridPadding>())
            {
                if (rank == 5 && method == GridInterpolation.Cubic) continue;
                yield return new(rank, align, method, padding);
                if (method == GridInterpolation.Nearest && padding == GridPadding.Reflection && !align)
                    yield return new(rank, align, method, padding, true);
            }
        }
    }

    internal TensorRegion Build(OperationKind kind, int side)
    {
        const int budget = 1 << 20;
        int axes = Rank - 2;
        if (kind == OperationKind.AffineGrid)
        {
            var transform = new AffineGrid(Rank == 4 ? [1, 1, 3, side] : [1, 1, 2, 3, side], Align);
            return new([new(ScalarType.Float32, [1, axes, axes + 1])], [new(transform, [0])], [1], budget);
        }
        var image = new TensorSpec(ScalarType.Float32, Rank == 4 ? [1, 1, 3, 4] : [1, 1, 2, 3, 4]);
        var grid = new TensorSpec(ScalarType.Float32, Rank == 4 ? [1, 2, side, axes] : [1, 2, 2, side, axes]);
        var sampling = new GridSampling(Rank, Method, Padding, Align, ReflectFirst);
        return new([image, grid], [new(sampling, [0, 1])], [2], budget);
    }

    internal (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var output = new float[program.Values[^1].Bytes / sizeof(float)];
        var tensor = new float[program.Values[0].Bytes / sizeof(float)];
        int axes = Rank - 2;
        if (program.Steps[0].Operation is AffineGrid transform)
        {
            for (int d = 0; d < axes; ++d)
            {
                tensor[d * (axes + 1) + d] = d == 1 ? -.5f : 1f;
                tensor[d * (axes + 1) + axes] = ((seed + d) % 3 - 1) * .25f;
            }
            for (int i = 0; i < output.Length; i += axes)
            {
                int index = i / axes;
                for (int d = 0; d < axes; ++d)
                {
                    int length = (int)transform.Size[^(1 + d)];
                    double value = length == 1 ? 0 : (2d * (index % length) - length + 1) / (Align ? length - 1 : length);
                    var row = tensor.AsSpan(d * (axes + 1));
                    output[i + d] = (float)(row[d] * value + row[axes]);
                    index /= length;
                }
            }
            return ([Bytes(tensor)], Bytes(output));
        }

        for (int i = 0; i < tensor.Length; ++i) tensor[i] = ((i + seed) % 13 - 6) * .25f;
        var grid = new float[program.Values[1].Bytes / sizeof(float)];
        ReadOnlySpan<float> coordinates = [-2.5f, -1.5f, -1, -.75f, -.25f, 0, .125f, .5f, .75f, 1, 1.5f, 3.25f, 6];
        for (int i = 0; i < grid.Length; ++i) grid[i] = coordinates[(i + (int)((uint)seed % 13)) % coordinates.Length];
        for (int i = 0; i < output.Length; ++i)
            output[i] = (float)Sample(tensor, grid.AsSpan(i * axes, axes), program.Values[0].Dimensions.AsSpan()[2..]);
        return ([Bytes(tensor), Bytes(grid)], Bytes(output));

        static byte[] Bytes(float[] array) => MemoryMarshal.AsBytes(array.AsSpan()).ToArray();
    }

    private double Sample(ReadOnlySpan<float> data, ReadOnlySpan<float> point, ReadOnlySpan<long> shape)
    {
        if (point.IsEmpty) return data[0];
        int length = (int)shape[0];
        int step = data.Length / length;
        double x = ((1d + point[^1]) * (Align ? length - 1 : length) - (Align ? 0 : 1)) / 2;
        if (ReflectFirst) x = Math.Clamp(Reflect(x + .5, length) - .5, 0, length - 1);
        int center = (int)(Method == GridInterpolation.Nearest ? Math.Round(x) : Math.Floor(x));
        int low = Method == GridInterpolation.Cubic ? -1 : 0;
        int high = Method == GridInterpolation.Cubic ? 2 : Method == GridInterpolation.Linear ? 1 : 0;
        double sum = 0;
        for (int delta = low; delta <= high; ++delta)
        {
            int position = center + delta;
            double distance = Math.Abs(position - x);
            double weight = Method switch
            {
                GridInterpolation.Nearest => 1,
                GridInterpolation.Linear => 1 - distance,
                _ when distance <= 1 => 1 + distance * distance * (1.25 * distance - 2.25),
                _ => -.75 * (distance - 1) * (distance - 2) * (distance - 2)
            };
            if (weight == 0) continue;
            if ((uint)position >= length)
            {
                if (Padding == GridPadding.Zeros) continue;
                if (Padding == GridPadding.Border) position = Math.Clamp(position, 0, length - 1);
                else position = Align ? (int)Reflect(position, length - 1) : (int)(Reflect(position + .5, length) - .5);
            }
            sum += weight * Sample(data.Slice(position * step, step), point[..^1], shape[1..]);
        }
        return sum;

        static double Reflect(double coordinate, int edge) => edge - Math.Abs(Math.Abs(coordinate) % (2 * edge) - edge);
    }
}
