using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Bound all broadcasted differences before lowering. A packed row pair uses
/// two Int64 indices. The static table for one operator is limited to one MiB.</summary>
public readonly record struct MetricLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }
    public int Rows { get; }
    public int Axis { get; }

    public MetricLayout(VectorMetric op, IReadOnlyList<TensorSpec> inputs)
    {
        if (!op.Accepts(inputs.Count) || inputs.Any(x => x.Type != ScalarType.Float32)) throw Invalid();
        int first = op.Reverse ? 1 : 0;
        var left = inputs[first];
        var dims = left.Dimensions.AsSpan();
        long source = left.Bytes;
        if (dims.Length < 1) throw Invalid();
        if (op.Condensed || op.Matrix)
        {
            if (dims.Length is < 2 or > 31) throw Invalid();
            TensorSpec distances;
            if (op.Condensed)
            {
                if (dims.Length != 2 || dims[0] < 2) throw Invalid();
                Rows = checked((int)dims[0]);
                long pairs = dims[0] * (dims[0] - 1) / 2;
                if (pairs > (1 << 20) / (2 * sizeof(long)))
                    throw new NotSupportedException("Condensed distance coordinate table exceeds one MiB.");
                distances = new(ScalarType.Float32, [pairs]);
            }
            else
            {
                var right = inputs[first + 1].Dimensions.AsSpan();
                if (right.Length != dims.Length || right[^1] != dims[^1] ||
                    !right[..^2].SequenceEqual(dims[..^2])) throw Invalid();
                distances = new(ScalarType.Float32, [.. dims[..^1], right[^2]]);
            }
            if (op.Reverse && (!inputs[0].Matches(distances) || !inputs[^1].Matches(distances))) throw Invalid();
            Output = op.Reverse ? left : distances;
            long storage = distances.Bytes, elements = storage / sizeof(float);
            if (op.UseProduct)
            {
                var b = inputs[1];
                long x = source / dims[^1], y = b.Bytes / dims[^1];
                long ax = source + 2 * x, by = b.Bytes + 2 * y;
                if (ax > int.MaxValue || by > int.MaxValue) throw Invalid();
                // Squared inputs, reductions and pads, scaled left operand, concatenations,
                // right transpose, product and clip. Charge static shapes and both pad constants.
                Workspace = source + b.Bytes + 2 * (x + y) + source + ax + 2 * by + 2 * storage +
                    (1 + 2 * dims.Length) * sizeof(long) + 4 * sizeof(float);
                Work = 2 * elements * (dims[^1] + 2) + 2 * elements +
                    (3 * source + 2L * b.Bytes) / sizeof(float);
                return;
            }
            long differences = storage * dims[^1];
            if (differences > int.MaxValue) throw Invalid();
            // Both index arrays, both gathers and the difference, or two
            // unsqueezed operands and the dense broadcasted difference.
            Workspace = op.Condensed
                ? 2 * elements * sizeof(long) + 3 * differences + sizeof(long)
                : source + inputs[first + 1].Bytes + differences + 3 * sizeof(long);
            Work = (3 * differences + storage) / sizeof(float);
            if (!op.Reverse) return;
            // Division, equality mask, guarded factor, unsqueeze, products and
            // either two additive scatters into a zero base or a row reduction.
            Workspace += 3 * storage + elements + sizeof(float) + differences +
                (op.Condensed ? 3 * source + 2 * sizeof(long) : 0);
            Work += (2 * differences + 3 * storage + (op.Condensed ? 3 * source : 0)) / sizeof(float);
            return;
        }
        if (!left.Matches(inputs[1])) throw Invalid();
        if (op.Kind == OperationKind.EuclideanDistance)
        {
            Output = new(ScalarType.Float32, []);
            Workspace = source;
            Work = 3 * source / sizeof(float);
            return;
        }
        long axis = op.Axis < 0 ? op.Axis + dims.Length : op.Axis;
        if ((ulong)axis >= (uint)dims.Length) throw Invalid();
        Axis = (int)axis;
        long[] shape = op.KeepDimensions ? [.. dims] : [.. dims[..Axis], .. dims[(Axis + 1)..]];
        if (op.KeepDimensions) shape[Axis] = 1;
        Output = new(ScalarType.Float32, shape);
        bool cosine = op.Kind == OperationKind.CosineSimilarity;
        Workspace = sizeof(long) + (cosine
            ? 3 * source + 4L * Output.Bytes + sizeof(float)
            : op.Epsilon != 0 ? 2 * source + sizeof(float) : source);
        Work = (cosine ? 8 * source + 4L * Output.Bytes : 4 * source) / sizeof(float);
    }

    private static InvalidDataException Invalid() =>
        new("Incompatible metric shapes, element types or intermediate size.");
}
