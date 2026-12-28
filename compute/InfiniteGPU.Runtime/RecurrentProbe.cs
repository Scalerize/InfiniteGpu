using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Independent scalar recurrence. Exercise both directions and the gate conventions of each path.</summary>
internal readonly record struct RecurrentProbe(RecurrentLayout Layout, RecurrentDirection Direction, bool Variant,
    bool HalfWeights = false)
{
    internal static RecurrentProbe Of(RecurrentLayer op) =>
        new(op.Layout, op.Direction, op.Relu || op.LinearBeforeReset || op.CoupleInputForget, op.HalfWeights);

    internal static IEnumerable<RecurrentProbe> Cases(OperationKind kind)
    {
        foreach (var layout in Enum.GetValues<RecurrentLayout>())
        foreach (var direction in Enum.GetValues<RecurrentDirection>())
        {
            if (layout != RecurrentLayout.Grouped && direction == RecurrentDirection.Reverse ||
                layout == RecurrentLayout.Cell && direction != RecurrentDirection.Forward) continue;
            bool linear = kind == OperationKind.GRU && layout != RecurrentLayout.Grouped;
            yield return new(layout, direction, linear);
            if (layout is RecurrentLayout.Stacked or RecurrentLayout.Packed &&
                kind is OperationKind.GRU or OperationKind.LSTM)
                yield return new(layout, direction, linear, true);
            if (kind == OperationKind.RNN || layout == RecurrentLayout.Grouped) yield return new(layout, direction, true);
        }
    }

    internal TensorRegion Build(OperationKind kind, int side)
    {
        bool cell = Layout == RecurrentLayout.Cell;
        bool grouped = Layout == RecurrentLayout.Grouped;
        bool packed = Layout == RecurrentLayout.Packed;
        bool lstm = kind == OperationKind.LSTM;
        var op = new RecurrentLayer(kind, 1, new(true, packed, !grouped, !grouped && lstm, false), Direction,
            output: cell ? RecurrentOutput.Hidden : RecurrentOutput.Sequence, layout: Layout,
            relu: kind == OperationKind.RNN && Variant, linearBeforeReset: kind == OperationKind.GRU && Variant,
            coupleInputForget: lstm && Variant, halfWeights: HalfWeights);
        int d = op.Directions, g = op.Gates;
        var inputs = new List<TensorSpec>
        {
            F(cell ? [side, 1] : packed ? [side * 3, 1] : [3, side, 1])
        };
        if (grouped)
        {
            inputs.AddRange([F([d, g, 1]), F([d, g, 1]), F([d, 2 * g])]);
        }
        else
        {
            if (packed) inputs.Add(new(ScalarType.Int64, [3]));
            for (int i = 0; i < op.States; i++) inputs.Add(F(cell ? [side, 1] : [d, side, 1]));
            for (int i = 0; i < d; i++) inputs.AddRange([F([g, 1]), F([g, 1]), F([g]), F([g])]);
        }
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Count)])], [inputs.Count], 2 << 20);
        static TensorSpec F(long[] shape) => new(ScalarType.Float32, shape);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (RecurrentLayer)program.Steps[0].Operation;
        bool grouped = op.Layout == RecurrentLayout.Grouped;
        bool packed = op.Layout == RecurrentLayout.Packed;
        int g = op.Gates, length = op.Layout == RecurrentLayout.Cell ? 1 : 3;
        var data = program.Values.Take(program.InputCount).Select(s => new byte[s.Bytes]).ToArray();
        if (packed) MemoryMarshal.Cast<byte, long>(data[1]).Fill(side);
        var x = Values(0);
        for (int i = 0; i < x.Length; ++i) x[i] = ((i + seed) % 17 - 8) * (1f / 16);
        var result = new float[x.Length * op.Directions];
        for (int d = 0; d < op.Directions; ++d)
        {
            int w = grouped ? 1 : 1 + (packed ? 1 : 0) + op.States + d * 4;
            int gate = grouped ? d * g : 0;
            int candidate = g == 4 && !grouped ? 2 : g - 1;
            if (g == 4) Values(w)[gate] = .25f;
            // Both are exactly halfway between binary16 neighbors. Ties
            // round to the even significand, 1 and 1/4 respectively.
            Values(w)[gate + candidate] = op.HalfWeights ? .999755859375f : 1f;
            Values(w + 1)[gate + candidate] = op.HalfWeights ? .2501220703125f : .25f;
            Values(w + (grouped ? 2 : 3))[(grouped ? 2 * gate + g : 0) + candidate] = .125f;
            bool reverse = op.Direction == RecurrentDirection.Reverse || d == 1;
            for (int b = 0; b < side; ++b)
            {
                double h = 0, c = 0;
                for (int k = 0; k < length; ++k)
                {
                    int t = reverse ? length - 1 - k : k;
                    double v = x[t * side + b];
                    double z = v + .25 * h + .125;
                    if (g == 1) h = op.Relu ? Math.Max(0, z) : Math.Tanh(z);
                    else if (g == 3)
                        h = .5 * (h + Math.Tanh(v + .125 * h + (op.LinearBeforeReset ? .0625 : .125)));
                    else
                    {
                        double write = 1 / (1 + Math.Exp(-.25 * v));
                        c = (op.CoupleInputForget ? 1 - write : .5) * c + write * Math.Tanh(z);
                        h = .5 * Math.Tanh(c);
                    }
                    int row = grouped ? (t * op.Directions + d) * side + b : (t * side + b) * op.Directions + d;
                    result[row] = (float)h;
                }
            }
        }
        return (data, MemoryMarshal.AsBytes(result.AsSpan()).ToArray());
        Span<float> Values(int i) => MemoryMarshal.Cast<byte, float>(data[i]);
    }
}
