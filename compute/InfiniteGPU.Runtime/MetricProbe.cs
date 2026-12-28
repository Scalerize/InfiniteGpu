using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Runtime;

internal static class MetricProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var op = kind.Operation switch
        {
            DistanceMatrix => new VectorMetric(DistanceMatrix, useProduct: kind.ProductMetric),
            CosineSimilarity => new VectorMetric(CosineSimilarity, kind.LeadingAxis ? 0 : -1, .125f),
            PairwiseDistance => new VectorMetric(PairwiseDistance, epsilon: kind.OffsetMetric ? .125f : 0,
                keepDimensions: kind.KeepMetricAxis),
            _ => new VectorMetric(kind.Operation)
        };
        var left = new TensorSpec(ScalarType.Float32, [3, side]);
        var right = new TensorSpec(ScalarType.Float32, [2, side]);
        var distances = new TensorSpec(ScalarType.Float32, op.Condensed ? [3] : [3, 2]);
        TensorSpec[] inputs = op.Kind switch
        {
            CondensedDistance => [left],
            DistanceMatrix => [left, right],
            CondensedDistanceGradient => [distances, left, distances],
            DistanceMatrixGradient => [distances, left, right, distances],
            _ => [left, left]
        };
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (VectorMetric)program.Steps[0].Operation;
        var data = Enumerable.Range(0, 3 * side).Select(i => ((seed + i * 7) % 17 - 8) * .125f).ToArray();
        var other = Enumerable.Range(0, op.Matrix ? 2 * side : data.Length)
            .Select(i => ((seed + i * 3) % 13 - 6) * .25f).ToArray();
        var expected = new float[program.Values[^1].Bytes / sizeof(float)];
        byte[][] inputs;
        if (op.Condensed || op.Matrix)
        {
            // Repeat one row to check how the zero-distance derivative is handled.
            if (op.Condensed) other = data;
            data.AsSpan(0, side).CopyTo(other.AsSpan(side));
            int count = op.Condensed ? 3 : 6;
            var distances = new float[count];
            var grad = new float[count];
            int pair = 0;
            for (int i = 0; i < 3; ++i)
            for (int j = op.Condensed ? i + 1 : 0; j < (op.Condensed ? 3 : 2); ++j)
            {
                int a = i * side, b = j * side;
                double norm = 0;
                for (int k = 0; k < side; ++k)
                {
                    float difference = data[a + k] - other[b + k];
                    norm += difference * difference;
                }
                float length = distances[pair] = (float)Math.Sqrt(norm);
                grad[pair] = (pair - 2) * .25f;
                if (!op.Reverse) expected[pair] = length;
                else if (length != 0)
                    for (int k = 0; k < side; ++k)
                    {
                        float delta = grad[pair] * (data[a + k] - other[b + k]) / length;
                        expected[a + k] += delta;
                        if (op.Condensed) expected[b + k] -= delta;
                    }
                ++pair;
            }
            inputs = op.Condensed
                ? op.Reverse ? [Bytes(grad), Bytes(data), Bytes(distances)] : [Bytes(data)]
                : op.Reverse ? [Bytes(grad), Bytes(data), Bytes(other), Bytes(distances)] : [Bytes(data), Bytes(other)];
        }
        else
        {
            inputs = [Bytes(data), Bytes(other)];
            int width = data.Length / expected.Length;
            for (int i = 0; i < expected.Length; ++i)
            {
                double normX = 0, normY = 0, dot = 0, squared = 0;
                for (int j = 0; j < width; ++j)
                {
                    int slot = op.Axis == 0 ? j * side + i : i * width + j;
                    double x = data[slot], y = other[slot];
                    normX += x * x;
                    normY += y * y;
                    dot += x * y;
                    double delta = x - y + op.Epsilon;
                    squared += delta * delta;
                }
                expected[i] = (float)(op.Kind == CosineSimilarity
                    ? dot / (Math.Max(op.Epsilon, Math.Sqrt(normX)) * Math.Max(op.Epsilon, Math.Sqrt(normY)))
                    : Math.Sqrt(squared));
            }
        }
        return (inputs, Bytes(expected));

        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }
}
