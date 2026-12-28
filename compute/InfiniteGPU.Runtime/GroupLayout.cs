using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Memory and arithmetic of the ordered subset actually computed.
/// Mean and inverse standard deviation are [N,G] values, not affine vectors.</summary>
public readonly record struct GroupLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public GroupLayout(ChannelNormalization op, IReadOnlyList<TensorSpec> inputs, int? first = null)
    {
        if (!op.Accepts(inputs.Count) || op.Groups is not long groups || !inputs[1].Matches(inputs[2]) ||
            first is int p && (p < 0 || p >= op.Projection))
            throw Invalid();
        var x = inputs[0];
        var stats = Statistics(x, inputs[1], groups);
        // The earliest preceding projection tells whether the full normalized
        // result or only the mean is already available in this ordered subset.
        bool paired = first.HasValue;
        long source = x.Bytes;
        long size = stats.Bytes;
        Output = op.Projection == 0 ? x : stats;

        // A joined rstd only needs the reciprocal when port 0 has already
        // produced the denominator. A preceding mean alone has no denominator.
        Workspace = op.Projection switch
        {
            0 => 6 * source + 4 * size + 2L * inputs[1].Bytes + sizeof(float) +
                (4 + 2 * x.Dimensions.Length) * sizeof(long),
            1 => paired ? 0 : source + size + 4 * sizeof(long),
            _ when first == 0 => size,
            _ => (paired ? 0 : source + size + 4 * sizeof(long)) + 2 * source + 4 * size + sizeof(float)
        };
        Work = op.Projection switch
        {
            0 => 8 * source / sizeof(float),
            1 => paired ? 0 : 2 * source / sizeof(float),
            _ when first == 0 => size / sizeof(float),
            _ => ((paired ? 3 : 5) * source + 3 * size) / sizeof(float)
        };
    }

    public GroupLayout(GroupNormAdjoint op, IReadOnlyList<TensorSpec> inputs, bool shared = false)
    {
        if (!op.Accepts(inputs.Count) || !inputs[0].Matches(inputs[1]) || !inputs[2].Matches(inputs[3]) ||
            !inputs[2].Matches(Statistics(inputs[1], inputs[4], op.Groups))) throw Invalid();
        var x = inputs[1];
        long source = x.Bytes;
        long size = inputs[2].Bytes;
        int rank = x.Dimensions.Length;
        Output = op.Projection == 0 ? x : inputs[4];
        // The grouped normalized activation is shared by dX and dWeight.
        long axes = (rank - 1) * sizeof(long);
        Workspace = op.Projection switch
        {
            0 => 10 * source + 4 * size + inputs[4].Bytes + (7 + 2 * rank) * sizeof(long),
            1 => (shared ? 0 : 3 * source + 2 * size + 6 * sizeof(long)) +
                2 * source + rank * sizeof(long) + axes,
            _ => axes
        };
        Work = source / sizeof(float) * (op.Projection switch { 0 => 13, 1 => shared ? 3 : 6, _ => 1 });
    }

    private static TensorSpec Statistics(TensorSpec x, TensorSpec weight, long groups)
    {
        var dims = x.Dimensions;
        if (x.Type != ScalarType.Float32 || dims.Length < 3 || dims[1] % groups != 0 ||
            x.Bytes / sizeof(float) / dims[0] / groups < 2 ||
            !weight.Matches(new(ScalarType.Float32, [dims[1]]))) throw Invalid();
        return new(ScalarType.Float32, [dims[0], groups]);
    }

    private static InvalidDataException Invalid() =>
        new("Incompatible group normalization geometry, statistics or affine parameters.");
}
