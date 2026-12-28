using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Concrete bounds for the attention kernel and for every unfused intermediate.
/// Keys are repeated only if a per-query mask cannot use the provider's grouped layout.</summary>
public readonly record struct AttentionLayout(AttentionGeometry Geometry, bool RepeatHeads, bool PadMask)
{
    public static AttentionLayout Resolve(Attention op, IReadOnlyList<TensorSpec> inputs)
    {
        if (!op.Accepts(inputs.Count)) throw Invalid();
        for (int i = 0; i < inputs.Count; i++)
            if (inputs[i].Type != ScalarType.Float32 && !(op.Masked && i == 3 && inputs[i].Type == ScalarType.Bool))
                throw Invalid();
        if (inputs[0].Dimensions.Length != (op.QueryHeads.HasValue ? 3 : 4)) throw Invalid();
        var g = AttentionGeometry.Resolve(inputs[0].Dimensions.AsSpan(), inputs[1].Dimensions.AsSpan(),
            inputs[2].Dimensions.AsSpan(), (int)inputs[0].Type, (int)inputs[2].Type, op.QueryHeads, op.KeyHeads)
            ?? throw Invalid();
        if (op.HasPast)
        {
            long length = g.History(inputs[^2].Dimensions.AsSpan(), inputs[^1].Dimensions.AsSpan()) ?? throw Invalid();
            g = g with { Total = checked(g.Keys + length) };
        }
        if (!op.Masked) return new(g, false, false);
        var mask = inputs[3].Dimensions.AsSpan();
        if (!g.CanBroadcastMask(mask, op.PadShortMask)) throw Invalid();
        return new(g, g.Heads != g.KeyHeads && mask.Length >= 3 && mask[^3] != 1,
            op.PadShortMask && !mask.IsEmpty && mask[^1] < g.Total);
    }

    public long Workspace(Attention op) => Workspace(op, false);

    internal long Workspace(Attention op, bool pairedWeights)
    {
        var g = Geometry;
        checked
        {
            long rows = g.Batch * g.Heads * g.Queries;
            long scores = rows * g.Total;
            // A standalone weights projection still produces the context as
            // a private value. A pair shares the full attention workspace.
            long projection = op.ReturnWeights && (op.Masked || op.Causal) ? Buffer(scores) : 0;
            if (pairedWeights)
            {
                if (!op.ReturnWeights) throw Invalid();
                return projection;
            }
            long bytes = 2L * Buffer(scores);
            if (op.ReturnWeights) bytes += projection + Buffer(rows * g.ValueWidth);
            if (op.Masked || op.Causal)
            {
                // Additive bias, expansion, safe bias, row maximum, empty flags
                // and the output before clearing fully masked rows.
                bytes += 3L * Buffer(scores) + Buffer(rows) + rows + Buffer(rows * g.ValueWidth);
                if (PadMask) bytes += Buffer(scores);
                if (op.Causal)
                    bytes += Buffer(g.Queries + g.Total, sizeof(long)) + scores + Buffer(scores);
                bytes += 256; // Shape, padding, axis and scalar constants.
            }
            if (RepeatHeads || op.HasPast)
            {
                long n = g.Batch * (RepeatHeads ? g.Heads : g.KeyHeads) * g.Total;
                long pair = (long)Buffer(n * g.KeyWidth) + Buffer(n * g.ValueWidth);
                if (op.HasPast) bytes += pair;
                if (RepeatHeads) bytes += pair + 512;
            }
            return bytes;
        }

        static int Buffer(long elements, int width = sizeof(float)) => elements <= int.MaxValue / width
            ? (int)(elements * width) : throw new InvalidDataException("Attention workspace exceeds limits.");
    }

    public long Work(Attention op)
    {
        var g = Geometry;
        long cost = 5 + 2 * (g.KeyWidth + g.ValueWidth) + (op.Causal ? 2 : 0) +
            (op.Masked ? 4 : 0) + (op.SoftCap > 0 ? 3 : 0);
        return checked(g.Batch * g.Heads * g.Queries * g.Total * cost);
    }

    private static InvalidDataException Invalid() => new("Invalid attention tensor dimensions or types.");
}
