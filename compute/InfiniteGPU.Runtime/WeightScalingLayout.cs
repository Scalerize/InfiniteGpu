using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Lengths and gains have the same rank as the weights and singleton
/// extents on every reduced axis. The first and last axes use dense reductions.</summary>
public readonly record struct WeightScalingLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public WeightScalingLayout(WeightScaling op, IReadOnlyList<TensorSpec> inputs, bool paired = false)
    {
        if (!op.Accepts(inputs.Count)) throw Invalid();
        int first = op.Reverse ? 1 : 0;
        var v = inputs[first];
        var g = inputs[first + 1];
        var dims = v.Dimensions;
        if (v.Type != ScalarType.Float32 || g.Type != v.Type || dims.Length < 2 ||
            op.Axis != 0 && op.Axis != dims.Length - 1 || dims.Length != g.Dimensions.Length ||
            op.Reverse && (!inputs[0].Matches(v) || !inputs[3].Matches(g))) throw Invalid();
        for (int i = 0; i < dims.Length; ++i)
            if (g.Dimensions[i] != (i == op.Axis ? dims[i] : 1)) throw Invalid();
        Output = op.Projection == 0 ? v : g;
        if (op.Projection == 1 && paired) return;
        long axes = (dims.Length - 1) * sizeof(long);
        long data = v.Bytes;
        long gains = g.Bytes;
        // A projected length or dG is already counted as a region value.
        // Charge its private buffer only if dV or W is the sole requested output.
        long temporary = op.Projection == 0 && !paired ? gains : 0;
        Workspace = axes + temporary + (op.Reverse
            ? op.Projection == 0 ? 3 * data + 3 * gains : data + gains
            : op.Projection == 0 ? gains : 0);
        Work = (op.Reverse
            ? op.Projection == 0 ? 5 * data + 3 * gains : 2 * data + gains
            : op.Projection == 0 ? 3 * data + 2 * gains : 2 * data + gains) / sizeof(float);
    }

    private static InvalidDataException Invalid() =>
        new("Invalid weight normalization geometry, type or saved lengths.");
}
