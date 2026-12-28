using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class RecurrentCellProbe
{
    internal static IEnumerable<RecurrentCellStep> Cases(OperationKind kind)
    {
        foreach (var variant in Enum.GetValues<CellVariant>())
        {
            var first = new RecurrentCellStep(variant, 0);
            if (first.Kind != kind) continue;
            for (int port = 0; port < first.Ports; ++port) yield return new(variant, port);
        }
    }

    internal static TensorRegion Build(RecurrentCellStep op, int side)
    {
        var specs = RecurrentCellLayout.Operands(op, 2, side);
        return new(specs, [new(op, [.. Enumerable.Range(0, specs.Length)])], [specs.Length], 1 << 20);
    }

    // A scalar reference in double precision. Feed the same nontrivial gates to
    // both derivative paths so the saved-state layout is tested independently.
    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (RecurrentCellStep)program.Steps[0].Operation;
        int n = (int)program.Values[0].Dimensions[1] / (op.Kind == OperationKind.CellUpdate ? (op.Gru ? 3 : 4) : 1);
        int m = n * (op.Gru ? 3 : 4);
        var x = Series(2 * m, 1);
        var h = Series(2 * m, 4);
        var bx = Series(m, 3);
        var bh = Series(m, 7);
        var state = Series(2 * n, 5);
        var dy = Series(2 * n, 9);
        var dc = Series(2 * n, 8);
        var saved = new float[2 * n * (op.Gru ? 5 : 4)];
        var y = new float[2 * n];
        var cy = new float[2 * n];
        var dx = new float[x.Length];
        var dh = new float[h.Length];
        var ds = new float[state.Length];
        for (int j = 0; j < y.Length; ++j)
        {
            int offset = j % n + j / n * m;
            int slot = j % n + j / n * saved.Length / 2;
            double Gate(int k) => (double)x[offset + n * k] + h[offset + n * k] + bx[j % n + n * k] + bh[j % n + n * k];
            double a = Sigmoid(Gate(0)), b = Sigmoid(Gate(1));
            saved[slot] = (float)a;
            saved[slot + n] = (float)b;
            double previous = state[j];
            if (op.Gru)
            {
                double hn = (double)h[offset + 2 * n] + bh[j % n + 2 * n];
                double c = Math.Tanh(x[offset + 2 * n] + bx[j % n + 2 * n] + a * hn);
                saved[slot + 2 * n] = (float)c;
                saved[slot + 3 * n] = state[j];
                saved[slot + 4 * n] = (float)hn;
                y[j] = (float)((1 - b) * c + b * previous);
                double gn = dy[j] * (1 - b) * (1 - c * c);
                dx[offset] = dh[offset] = (float)(gn * hn * a * (1 - a));
                dx[offset + n] = dh[offset + n] = (float)(dy[j] * (previous - c) * b * (1 - b));
                dx[offset + 2 * n] = (float)gn;
                dh[offset + 2 * n] = (float)(gn * a);
                ds[j] = (float)(dy[j] * b);
            }
            else
            {
                double c = Math.Tanh(Gate(2)), d = Sigmoid(Gate(3));
                saved[slot + 2 * n] = (float)c;
                saved[slot + 3 * n] = (float)d;
                cy[j] = (float)(b * previous + a * c);
                double value = Math.Tanh(cy[j]);
                y[j] = (float)(d * value);
                double grad = dc[j] + dy[j] * d * (1 - value * value);
                ds[j] = (float)(grad * b);
                dx[offset] = (float)(grad * c * a * (1 - a));
                dx[offset + n] = (float)(grad * previous * b * (1 - b));
                dx[offset + 2 * n] = (float)(grad * a * (1 - c * c));
                dx[offset + 3 * n] = (float)(dy[j] * value * d * (1 - d));
            }
        }

        float[][] inputs = op.Variant switch
        {
            CellVariant.Gru or CellVariant.Lstm => [x, h, state, bx, bh],
            CellVariant.GruDifferentiable => [dy, x, h, state, bx, bh],
            CellVariant.LstmDifferentiable => [dy, dc, x, h, bx, bh, state, cy],
            CellVariant.GruGradient => [dy, saved],
            _ => [dy, dc, state, cy, saved]
        };
        float[][] results = op.Variant switch
        {
            CellVariant.Gru => [y, saved],
            CellVariant.Lstm => [y, cy, saved],
            CellVariant.LstmGradientImpl => [dx, ds, Sum(dx)],
            _ when op.Gru => [dx, dh, ds, Sum(dx), Sum(dh)],
            _ => [dx, dx, ds, Sum(dx), Sum(dx)]
        };
        return ([.. inputs.Select(Bytes)], Bytes(results[op.Projection]));

        float[] Series(int length, int offset) => [.. Enumerable.Range(0, length)
            .Select(i => (float)(((i * 3L + offset + (uint)seed) % 17 - 8) * .0625))];
        float[] Sum(float[] values) => [.. Enumerable.Range(0, m).Select(i => values[i] + values[i + m])];
        static double Sigmoid(double value) => 1d / (1 + Math.Exp(-value));
        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }
}
