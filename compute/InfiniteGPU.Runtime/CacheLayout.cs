using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal sealed class CacheLayout
{
    internal TensorSpec Output { get; }
    internal long LastStart { get; }
    internal long Workspace { get; }
    internal long Work { get; }

    internal CacheLayout(CacheUpdate op, TensorSpec[] inputs)
    {
        var cache = inputs[0].Dimensions;
        var update = inputs[1].Dimensions;
        if (inputs[0].Type != ScalarType.Float32 || inputs[1].Type != ScalarType.Float32 ||
            op.Axis >= cache.Length || cache.Length != update.Length ||
            op.Positioned && (inputs[2].Type != ScalarType.Int64 ||
                inputs[2].Dimensions.AsSpan() is not [long rows] || rows != cache[0])) throw Invalid();
        for (int i = 0; i < cache.Length; ++i)
            if (i == op.Axis ? update[i] > cache[i] : update[i] != cache[i]) throw Invalid();

        long count = update[op.Axis];
        long batch = cache[0];
        LastStart = op.Circular ? long.MaxValue : cache[op.Axis] - count;
        Output = inputs[0];
        // Scalar parameters, axes, update shape, time vector and expanded int64 scatter indices.
        long elements = inputs[1].Bytes / sizeof(float);
        long positions = 8 + 3L * cache.Length + 2 * count + elements;
        if (op.Positioned)
        {
            // Reserve comparison masks at full index width for a conservative unfused bound.
            positions += 5 * batch + batch * count * (op.Circular ? 2 : 1);
        }
        Workspace = checked(positions * sizeof(long));
        Work = checked(positions + elements + inputs[0].Bytes / sizeof(float));
    }

    private static InvalidDataException Invalid() => new("Invalid cache update dimensions or element type.");
}
