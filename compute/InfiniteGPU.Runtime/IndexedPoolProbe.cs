using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class IndexedPoolProbe
{
    internal static TensorRegion Gradient(ProbeKind kind, int side)
    {
        IndexedPooling positions = kind.AdaptiveWindow ? new([1, side], true)
            : new(new Pooling(OperationKind.MaxPool, [1, 3], [1, 2], [], []), true);
        TensorSpec[] inputs = [new(ScalarType.Float32, [1, 2, 1, side]),
            new(ScalarType.Float32, [1, 2, 1, 2 * side + 1]), new(ScalarType.Int64, [1, 2, 1, side])];
        if (kind.ReplayPool) return new(inputs[..2], [new(new IndexedPoolAdjoint(positions), [0, 1])], [2], 1 << 20);
        return new(inputs, [new(new IndexedPoolAdjoint(positions), [0, 1, 2])], [3], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) GradientData(int side, int seed, bool replay = false)
    {
        int n = 2 * side + 1;
        var source = new float[2 * n];
        var gradient = new float[2 * side];
        var indices = new long[gradient.Length];
        var result = new float[source.Length];
        for (int channel = 0; channel < 2; ++channel)
        for (int i = 0; i < side; ++i)
        {
            int j = channel * side + i;
            gradient[j] = ((seed + j * 7) % 17 - 8) * .125f;
            int position = 2 * i + (i % 2 == 0 ? 2 : 0);
            source[channel * n + position] = 1;
            indices[j] = position;
            result[channel * n + position] += gradient[j];
        }
        if (replay) return ([Bytes(gradient), Bytes(source)], Bytes(result));
        return ([Bytes(gradient), Bytes(source), MemoryMarshal.AsBytes(indices.AsSpan()).ToArray()], Bytes(result));

        static byte[] Bytes(float[] array) => MemoryMarshal.AsBytes(array.AsSpan()).ToArray();
    }

    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        bool indices = kind.Output == ScalarType.Int64;
        IndexedPooling op = kind.AdaptiveWindow ? new([side], indices)
            : new(new Pooling(OperationKind.MaxPool, [3], [2], [], []), indices);
        return new([new(ScalarType.Float32, [1, 2, 2 * side + 1])], [new(op, [0])], [1], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (IndexedPooling)program.Steps[0].Operation;
        int n = 2 * side + 1;
        float[] x = [.. Enumerable.Range(0, 2 * n).Select(i => ((seed + i * 7) % 17 - 8) * .125f)];
        x[0] = x[1] = x[2] = 3;
        var positions = new long[2 * side];
        var values = new float[2 * side];
        // Adaptive windows in a 2N+1 sample plane are [2i,2i+3), just like the fixed fixture.
        for (int channel = 0; channel < 2; ++channel)
        for (int i = 0; i < side; ++i)
        {
            int best = 2 * i;
            for (int j = best + 1; j < 2 * i + 3; j++)
                if (x[channel * n + j] > x[channel * n + best]) best = j;
            positions[channel * side + i] = best;
            values[channel * side + i] = x[channel * n + best];
        }
        byte[] expected = op.Indices ? MemoryMarshal.AsBytes(positions.AsSpan()).ToArray()
            : MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        return ([MemoryMarshal.AsBytes(x.AsSpan()).ToArray()], expected);
    }
}
