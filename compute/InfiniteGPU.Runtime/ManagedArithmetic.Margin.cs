using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    private static void ClassMargin(MarginObjective op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Span<byte> bytes, CancellationToken token)
    {
        var shape = new MarginLayout(op, inputs);
        if (!output.Matches(shape.Output)) throw Incompatible();
        int slot = op.Gradient ? 1 : 0;
        var x = Floats(data[slot]);
        var labels = MemoryMarshal.Cast<byte, long>(data[slot + 1].Span);
        var weights = op.Weighted ? Floats(data[^1]) : default;
        var upstream = op.Gradient ? Floats(data[0]) : default;
        var mask = op.Gradient && op.Multiple ? Floats(data[^1]) : default;
        var result = MemoryMarshal.Cast<byte, float>(bytes);
        int columns = shape.Classes;
        float unit = (float)(1d / (op.Reduction == LossReduction.Mean ? (long)columns * shape.Rows : columns));
        for (int i = 0; i < labels.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (labels[i] < (op.Multiple ? -1 : 0) || labels[i] >= columns) throw Incompatible();
        }

        // A bounded per-row bitset identifies positive classes. Repeated labels
        // still contribute independently, in the order supplied by the caller.
        Span<ulong> positive = stackalloc ulong[MarginLayout.MaximumClasses / 64];
        positive = positive[..((columns + 63) / 64)];
        if (op.Gradient) result.Clear();
        double total = 0;
        for (int row = 0; row < shape.Rows; ++row)
        {
            token.ThrowIfCancellationRequested();
            int offset = row * columns;
            var scores = x.Slice(offset, columns);
            var targets = labels.Slice(row * shape.LabelWidth, shape.LabelWidth);
            int length = 0;
            positive.Clear();
            while (length < targets.Length && targets[length] != -1)
            {
                int index = (int)targets[length++];
                positive[index >> 6] |= 1UL << (index & 63);
            }
            if (op.Mask || !mask.IsEmpty)
                for (int index = 0; index < columns; index++)
                {
                    float flag = Present(positive, index) ? 1f : 0f;
                    if (op.Mask) result[offset + index] = flag;
                    else if (mask[offset + index] != flag) throw Incompatible();
                }
            if (op.Mask) continue;
            float one = 0;
            double many = 0;
            for (int j = 0; j < length; j++)
            {
                if ((j & 15) == 0) token.ThrowIfCancellationRequested();
                int target = (int)targets[j];
                float shift = op.Margin - scores[target];
                for (int index = 0; index < columns; ++index)
                {
                    if (Present(positive, index)) continue;
                    float gap = shift + scores[index];
                    if (!(gap > 0)) continue;
                    if (op.Gradient)
                    {
                        float delta = op.Squared ? 2 * unit * gap : unit;
                        if (!weights.IsEmpty) delta *= weights[target];
                        result[offset + target] -= delta;
                        result[offset + index] += delta;
                    }
                    else if (op.Multiple) many += gap;
                    else
                    {
                        float term = op.Squared ? gap * gap : gap;
                        if (!weights.IsEmpty) term *= weights[target];
                        one += term;
                    }
                }
            }
            if (op.Gradient)
            {
                var gradient = result.Slice(offset, columns);
                TensorPrimitives.Multiply(gradient, upstream.Length == 1 ? upstream[0] : upstream[row], gradient);
                continue;
            }
            float sum = op.Multiple ? (float)many : one;
            if (op.Reduction == LossReduction.None) result[row] = sum / columns;
            else total += op.Multiple ? sum : sum / columns;
        }
        if (!op.Gradient && !op.Mask && op.Reduction != LossReduction.None)
        {
            if (op.Multiple) total /= columns;
            if (op.Reduction == LossReduction.Mean) total /= shape.Rows;
            result[0] = (float)total;
        }

        static bool Present(ReadOnlySpan<ulong> set, int index) => (set[index >> 6] & (1UL << (index & 63))) != 0;
    }
}
