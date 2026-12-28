using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public readonly record struct AttentionResultLayout
{
    public TensorSpec Output { get; }
    public AttentionGeometry Geometry { get; }
    public long Workspace { get; }
    public long Work { get; }

    public AttentionResultLayout(AttentionResult op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs.Any(x => x.Type != ScalarType.Float32))
            throw Invalid();
        int q = op.Backward ? 1 : 0;
        var operands = inputs[q..(q + 3)];
        if (op.SequenceMajor)
        {
            for (int i = 0; i < operands.Length; ++i)
            {
                if (operands[i].Dimensions is not [var batch, var length, var heads, var width]) throw Invalid();
                operands[i] = new(ScalarType.Float32, [batch, heads, length, width]);
            }
        }
        if (op.Layer.Masked)
        {
            if (inputs[^1].Dimensions.Length is not (2 or 4)) throw Invalid();
            operands = [.. operands, inputs[^1]];
        }
        Geometry = AttentionLayout.Resolve(op.Layer, operands).Geometry;
        var g = Geometry;
        if (g.Heads != g.KeyHeads || g.KeyWidth != g.ValueWidth) throw Invalid();
        var rows = new TensorSpec(ScalarType.Float32, op.Column
            ? [g.Batch, g.Heads, g.Queries, 1] : [g.Batch, g.Heads, g.Queries]);
        var scores = new TensorSpec(ScalarType.Float32, g.Scores);
        if (op.Backward && (!Same(inputs[0], inputs[q]) || !Same(inputs[4], inputs[q]) || !Same(inputs[5], rows)))
            throw Invalid();
        // A broadcast mask would require a sum over every expanded axis for dBias.
        // Only accept the projection when every score has an independent offset.
        if (op.Backward && op.Projection == 3 && !Same(inputs[^1], scores)) throw Invalid();
        Output = op.Backward ? op.Projection == 3 ? inputs[^1] : inputs[1 + op.Projection]
            : op.Projection == 0 ? inputs[0] : rows;

        // Charge the entire tuple's graph once even if the caller asks for a
        // single projection. Individual result buffers are counted separately.
        checked
        {
            long width = g.KeyWidth;
            long scoreBytes = scores.Bytes;
            long kv = operands[1].Bytes;
            long query = operands[0].Bytes;
            long savedRows = rows.Bytes;
            long causal = op.Layer.Causal
                ? (g.Queries + g.Keys) * (2 * sizeof(long)) + g.Queries * g.Keys : 0;
            // K transpose, scaled matmul, optional bias/mask and the constants.
            long common = kv + (2 + (op.Layer.Masked || op.Layer.Causal ? 1 : 0)) * scoreBytes + causal + 256;
            // Restore probabilities with the saved row normalizer. Include
            // both transposes for dK and dV, the product used for dot(dY,Y),
            // and the native sequence-major copy of each output.
            Workspace = common + (op.Backward
                ? 9 * scoreBytes + kv + query + 2 * savedRows + query + 2 * kv
                : 3 * scoreBytes + 8 * savedRows);
            if (op.SequenceMajor)
                Workspace += op.Backward ? 4 * query + 4 * kv : 2 * query + 2 * kv;
            if (op.Backward && op.Layer.Masked) Workspace += scoreBytes;
            long count = scoreBytes / sizeof(float);
            Work = count * ((op.Backward ? 10 : 4) * width + (op.Backward ? 12 : 9)) +
                (op.Backward ? 2 * query / sizeof(float) : savedRows / sizeof(float));
        }
    }

    private static bool Same(TensorSpec a, TensorSpec b) => a.Dimensions.AsSpan().SequenceEqual(b.Dimensions.AsSpan());
    private static InvalidDataException Invalid() => new("Invalid attention operands or saved statistics.");
}
