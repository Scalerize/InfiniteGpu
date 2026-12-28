using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal sealed class SeriesLayout
{
    internal TensorSpec Output { get; }
    internal long Work { get; }
    internal int Length { get; }
    internal int Inner { get; }
    internal uint Reduced { get; }

    internal SeriesLayout(TensorSeries op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs[0].IsAffineQuantized ||
            inputs[0].Type != ScalarType.Float32 && (op.Kind != OperationKind.ReduceXor ||
                inputs[0].Type is not (ScalarType.Float64 or ScalarType.Int32 or ScalarType.Int64 or ScalarType.Bool)))
            throw Invalid();
        var input = inputs[0];
        var shape = input.Dimensions.AsSpan();
        int rank = shape.Length;
        var entries = op.Dimensions.AsSpan();
        long cells = input.Bytes / (input.Type switch
        {
            ScalarType.Float32 or ScalarType.Int32 => 4, ScalarType.Bool => 1, _ => 8
        });
        Work = cells;
        Output = input;
        switch (op.Kind)
        {
            case OperationKind.ReduceXor:
            case OperationKind.CountNonZero:
                uint reduction = 0;
                foreach (long d in entries)
                {
                    uint flag = 1u << Index(d, Math.Max(1, rank));
                    if ((reduction & flag) != 0) throw Invalid();
                    reduction |= flag;
                }
                Reduced = reduction == 0 ? uint.MaxValue : reduction;
                if (op.Kind == OperationKind.ReduceXor)
                {
                    long[] dims = op.Variant
                        ? [.. input.Dimensions.Select((extent, i) => (Reduced & 1u << i) == 0 ? extent : 1)]
                        : [.. input.Dimensions.Where((_, i) => (Reduced & 1u << i) == 0)];
                    Output = new(ScalarType.UInt64, dims);
                }
                else Output = new(ScalarType.Int64, [.. input.Dimensions.Where((_, i) => (Reduced & 1u << i) == 0)]);
                Work = cells * (rank + 1);
                return;
            case OperationKind.NonZeroStatic:
                if (rank == 0) throw Invalid();
                Output = new(ScalarType.Int64, [op.Count, rank]);
                Work = (cells + op.Count) * rank;
                return;
            case OperationKind.SumToSize:
                if (entries.Length > rank) throw Invalid();
                for (int i = 1; i <= entries.Length; ++i)
                    if (entries[^i] != 1 && entries[^i] != shape[^i]) throw Invalid();
                Output = new(ScalarType.Float32, entries);
                Work = cells * (entries.Length + 1);
                return;
            case OperationKind.MaskScale:
            case OperationKind.MaskedScatter:
            case OperationKind.MaskedScatterGradient:
                ScalarType maskType = op.Kind == OperationKind.MaskScale && op.Variant ? ScalarType.UInt8 : ScalarType.Bool;
                if (inputs[1].Type != maskType || !shape.SequenceEqual(inputs[1].Dimensions.AsSpan()) ||
                    inputs.Length == 3 && inputs[2].Type != ScalarType.Float32) throw Invalid();
                if (op.Kind == OperationKind.MaskedScatterGradient) Output = new(ScalarType.Float32, entries);
                if (op is { Kind: OperationKind.MaskedScatter, Variant: true } && inputs[2].Dimensions.Length != 1)
                    throw Invalid();
                Work = 2 * cells + Output.Bytes / 4;
                return;
            case OperationKind.TakeFlat:
            case OperationKind.PutFlat:
                if (inputs[1].Type != ScalarType.Int64) throw Invalid();
                if (op.Kind == OperationKind.TakeFlat)
                    Output = new(ScalarType.Float32, inputs[1].Dimensions.AsSpan());
                else if (inputs[2].Type != ScalarType.Float32 || inputs[2].Bytes != inputs[1].Bytes / 2)
                    throw Invalid();
                Work = cells + 3L * (inputs[1].Bytes / 8);
                return;
            case OperationKind.ValueSelectionGradient:
                if (inputs[1].Type != ScalarType.Int64 || !shape.SequenceEqual(inputs[1].Dimensions.AsSpan())) throw Invalid();
                Output = new(ScalarType.Float32, entries);
                shape = Output.Dimensions.AsSpan();
                rank = shape.Length;
                break;
        }

        int axis = Index(op.Axis, rank);
        Length = (int)shape[axis];
        int inner = 1;
        for (int i = rank - 1; i > axis; --i) inner *= (int)shape[i];
        Inner = inner;
        switch (op.Kind)
        {
            case OperationKind.ValueSelectionGradient:
                var reduced = Remove(shape, axis, op.Variant);
                if (!reduced.AsSpan().SequenceEqual(input.Dimensions.AsSpan())) throw Invalid();
                Work = Output.Bytes / 4 + cells;
                break;
            case OperationKind.LogCumSumExp:
                Work = cells * 24;
                break;
            case OperationKind.CumProdGradient:
                if (!input.Matches(inputs[1]) || !input.Matches(inputs[2])) throw Invalid();
                Work = cells * 6;
                break;
            case OperationKind.Difference:
                if (op.Count >= Length) throw Invalid();
                var diff = shape.ToArray();
                diff[axis] -= op.Count;
                Output = new(ScalarType.Float32, diff);
                Work = cells * op.Count;
                break;
            case OperationKind.Trapezoid:
            case OperationKind.CumTrapezoid:
                if (Length < 2 || op.Variant && !inputs[1].Matches(input) &&
                    (inputs[1].Type != ScalarType.Float32 || inputs[1].Dimensions is not [var n] || n != Length))
                    throw Invalid();
                var result = op.Kind == OperationKind.Trapezoid ? Remove(shape, axis, false) : shape.ToArray();
                if (op.Kind == OperationKind.CumTrapezoid) result[axis]--;
                Output = new(ScalarType.Float32, result);
                Work = cells * 5;
                break;
            default: throw Invalid();
        }
    }

    private static long[] Remove(ReadOnlySpan<long> shape, int axis, bool keep) =>
        keep ? [.. shape[..axis], 1, .. shape[(axis + 1)..]] : [.. shape[..axis], .. shape[(axis + 1)..]];

    private static int Index(long axis, int rank) =>
        axis >= -rank && axis < rank ? (int)(axis < 0 ? axis + rank : axis) : throw Invalid();

    private static InvalidDataException Invalid() => new("Invalid axis, shape or dtype for a bounded series.");
}
