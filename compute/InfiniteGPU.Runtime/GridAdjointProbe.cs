using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class GridAdjointProbe
{
    internal static IEnumerable<ProbeKind> Cases(OperationKind kind)
    {
        bool sample = kind == OperationKind.GridSampleGradient;
        foreach (var key in GridProbe.Cases(sample ? OperationKind.GridSample : OperationKind.AffineGrid))
        {
            if (key.Method == GridInterpolation.Cubic || key.Padding == GridPadding.Reflection) continue;
            yield return new(kind, ScalarType.Float32) { Grid = key };
            if (sample) yield return new(kind, ScalarType.Float32) { Grid = key, GridCoordinates = true };
        }
    }

    internal static TensorRegion Build(ProbeKind key, int side)
    {
        int d = key.Grid.Rank - 2;
        int count = Math.Min(64, side);
        var grid = new TensorSpec(ScalarType.Float32, d == 2 ? [1,1,count,d] : [1,1,1,count,d]);
        if (key.Operation == OperationKind.AffineGridGradient)
        {
            var transform = new AffineGrid(d == 2 ? [1,1,1,count] : [1,1,1,1,count], key.Grid.Align);
            return new([grid], [new(new GridAdjoint(transform), [0])], [1], 1 << 20);
        }
        var sampler = new GridSampling(key.Grid.Rank, key.Grid.Method, key.Grid.Padding, key.Grid.Align);
        var dx = new TensorSpec(ScalarType.Float32, d == 2 ? [1,2,2,2] : [1,2,2,2,2]);
        var dy = new TensorSpec(ScalarType.Float32, d == 2 ? [1,2,1,count] : [1,2,1,1,count]);
        return new([dy,dx,grid], [new(new GridAdjoint(sampler,key.GridCoordinates), [0,1,2])], [3], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(ProbeKind key, TensorRegion region, int seed)
    {
        static byte[] Raw(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        int d = key.Grid.Rank - 2;
        int count = checked((int)region.Values[region.InputCount - 1].Dimensions[^2]);
        var output = new float[region.Values[^1].Bytes / sizeof(float)];
        var grid = new float[count * d];
        float factor = 1 + (seed & 1);
        if (key.Operation == OperationKind.AffineGridGradient)
        {
            // Only the first point supplies a seed. Every other axis is a singleton.
            for (int i = 0; i < d; ++i)
            {
                grid[i] = factor * (i + 1);
                output[i * (d+1)] = grid[i] * (count == 1 ? 0f : key.Grid.Align ? -1f : 1f / count - 1f);
                output[i * (d+1) + d] = grid[i];
            }
            return ([Raw(grid)], Raw(output));
        }
        int pixels = 1 << d;
        bool linear = key.Grid.Method == GridInterpolation.Linear;
        int selected = linear ? pixels : 1;
        var image = new float[2 * pixels];
        for (int i = 0; i < image.Length; ++i) image[i] = (1 + i / pixels) * (1 + i % pixels);
        var derivative = new float[2 * count];
        for (int i = 0; i < count; ++i) (derivative[i],derivative[count+i]) = (factor,-2 * factor);
        if (key.GridCoordinates)
        {
            if (linear)
                for (int i = 0; i < output.Length; ++i)
                    output[i] = -3f * factor * (1 << (i % d)) * (key.Grid.Align ? .5f : 1f);
        }
        else
            for (int i = 0; i < selected; ++i)
                (output[i],output[pixels+i]) = (factor * count / selected, -2f * factor * count / selected);
        return ([Raw(derivative),Raw(image),Raw(grid)], Raw(output));
    }
}
