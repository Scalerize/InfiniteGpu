using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class FractionalPoolProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        int n = Math.Max(2, side);
        bool indices = kind.Output == ScalarType.Int64;
        bool volume = kind.SpatialRank == 3;
        var operation = volume ? new FractionalPooling([2, 2, 2], [1, 1, n], indices)
            : new FractionalPooling([2, 2], [1, n], indices);
        var input = new TensorSpec(ScalarType.Float32, volume ? [1, 1, 3, 3, n * 2] : [1, 1, 2, n * 2]);
        var offsets = new TensorSpec(ScalarType.Float32, [1, 1, kind.SpatialRank]);
        return new([input, offsets], [new(operation, [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        int cells = program.Values[0].Bytes / sizeof(float);
        var op = (FractionalPooling)program.Steps[0].Operation;
        int n = (int)op.OutputSize[^1];
        float[] input = [.. Enumerable.Range(0, cells).Select(i => i * .125f - seed % 16)];
        float[] samples = [.. Enumerable.Repeat(.25f, op.SpatialRank)];
        // Unit-height and unit-depth outputs use the final window, with
        // width-two strides dividing the last row into adjacent pairs.
        long[] maxima = [.. Enumerable.Range(0, n).Select(i => (long)(cells - 2 * n + 2 * i + 1))];
        float[] values = [.. maxima.Select(i => input[i])];
        byte[] expected = op.Indices ? MemoryMarshal.AsBytes(maxima.AsSpan()).ToArray() : Bytes(values);
        return ([Bytes(input), Bytes(samples)], expected);

        static byte[] Bytes(float[] items) => MemoryMarshal.AsBytes(items.AsSpan()).ToArray();
    }
}
