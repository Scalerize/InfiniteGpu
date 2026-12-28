using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Runtime;

/// <summary>Resolves every output, intermediate and static shape before allocating a product graph.</summary>
public sealed class ContractionLayout
{
    public readonly record struct Pair(int Left, int Right);
    public ImmutableArray<Pair> Chain { get; } = [];
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }
    public int Axis { get; }

    public ContractionLayout(DenseContraction op, IReadOnlyList<TensorSpec> inputs)
    {
        if (!op.Accepts(inputs.Count) || inputs.Any(x => x.Type != ScalarType.Float32)) throw Invalid();
        var a = inputs[0].Dimensions;
        var b = inputs[1].Dimensions;
        checked
        {
            switch (op.Kind)
            {
                case CrossProduct:
                {
                    if (a.Length != b.Length) throw Invalid();
                    long axis = op.Axis ?? a.IndexOf(3);
                    if (op.Axis < 0) axis += a.Length;
                    if (axis < 0 || axis >= a.Length || a[(int)axis] != 3 || b[(int)axis] != 3) throw Invalid();
                    Axis = (int)axis;
                    var shape = a.ToArray();
                    for (int i = 0; i < shape.Length; ++i)
                    {
                        if (a[i] != b[i] && a[i] != 1 && b[i] != 1) throw Invalid();
                        shape[i] = Math.Max(a[i], b[i]);
                    }
                    Output = new(ScalarType.Float32, shape);
                    Workspace = 6 * sizeof(long) + 2L * (inputs[0].Bytes + (long)inputs[1].Bytes + Output.Bytes);
                    Work = 3L * Output.Bytes / sizeof(float);
                    break;
                }
                case KroneckerProduct:
                {
                    int rank = Math.Max(a.Length, b.Length);
                    if (rank > 16 && !a.IsEmpty && !b.IsEmpty) throw Invalid();
                    var shape = new long[rank];
                    for (int i = 1; i <= rank; ++i)
                        shape[^i] = (i <= a.Length ? a[^i] : 1) * (i <= b.Length ? b[^i] : 1);
                    Output = new(ScalarType.Float32, shape);
                    if (!a.IsEmpty && !b.IsEmpty)
                        Workspace = 5L * rank * sizeof(long) + inputs[0].Bytes + inputs[1].Bytes + Output.Bytes;
                    Work = Output.Bytes / sizeof(float);
                    break;
                }
                case BilinearProduct:
                {
                    var weights = inputs[2].Dimensions;
                    if (a.IsEmpty || a.Length != b.Length || weights.Length != 3 ||
                        !a.AsSpan()[..^1].SequenceEqual(b.AsSpan()[..^1]) ||
                        a[^1] != weights[1] || b[^1] != weights[2] ||
                        inputs.Count == 4 && !inputs[3].Dimensions.AsSpan().SequenceEqual([weights[0]]))
                        throw Invalid();
                    var shape = a.ToArray();
                    shape[^1] = weights[0];
                    Output = new(ScalarType.Float32, shape);
                    // [B,1,1,L] @ [1,O,L,R] @ [B,1,R,1] -> [B,O,1,1].
                    // Charge all reshapes, even when an engine returns an alias.
                    long temporary = Output.Bytes * weights[2];
                    if (temporary > int.MaxValue) throw Invalid();
                    Workspace = (12L + a.Length) * sizeof(long) + inputs[0].Bytes + inputs[1].Bytes +
                        inputs[2].Bytes + temporary + Output.Bytes * (inputs.Count == 4 ? 2L : 1L);
                    Work = Output.Bytes / sizeof(float) *
                        (2 * weights[2] * (weights[1] + 1) + (inputs.Count == 4 ? 1 : 0));
                    break;
                }
                case MultiDot:
                    (Output, Chain, Workspace, Work) = Plan(inputs);
                    break;
                default: throw Invalid();
            }
        }
    }

    // Standard optimal matrix-chain recurrence. An endpoint vector is a row or column,
    // depending on its position. A missing singleton remains implicit in MatMul.
    private static (TensorSpec, ImmutableArray<Pair>, long, long) Plan(IReadOnlyList<TensorSpec> inputs)
    {
        int n = inputs.Count;
        var size = new long[n + 1];
        for (int i = 0; i < n; ++i)
        {
            var shape = inputs[i].Dimensions;
            if (shape.Length != 2 && !(shape.Length == 1 && (i == 0 || i == n - 1))) throw Invalid();
            long rows = i == 0 && shape.Length == 1 ? 1 : shape[0];
            if (i != 0 && size[i] != rows) throw Invalid();
            size[i] = rows;
            size[i + 1] = i == n - 1 && shape.Length == 1 ? 1 : shape[^1];
        }
        var cost = new long[n, n];
        var split = new int[n, n];
        for (int d = 1; d < n; ++d)
        for (int i = 0; i < n - d; ++i)
        {
            int j = i + d;
            cost[i, j] = long.MaxValue;
            long cells = size[i] * size[j + 1];
            if (cells > int.MaxValue / sizeof(float)) continue;
            for (int k = i; k < j; ++k)
            {
                long multiplications = cells * size[k + 1];
                if (cost[i, k] > long.MaxValue - multiplications ||
                    cost[k + 1, j] > long.MaxValue - multiplications - cost[i, k]) continue;
                long total = cost[i, k] + cost[k + 1, j] + multiplications;
                if (total >= cost[i, j]) continue;
                cost[i, j] = total;
                split[i, j] = k;
            }
        }
        if (cost[0, n - 1] > long.MaxValue / 2) throw Invalid();
        var steps = ImmutableArray.CreateBuilder<Pair>(n - 1);
        long bytes = 0;
        Emit(0, n - 1);
        long[] shapeOut = inputs[0].Dimensions.Length == 1
            ? inputs[^1].Dimensions.Length == 1 ? [] : [size[n]]
            : inputs[^1].Dimensions.Length == 1 ? [size[0]] : [size[0], size[n]];
        return (new(ScalarType.Float32, shapeOut), steps.MoveToImmutable(), bytes, 2 * cost[0, n - 1]);

        int Emit(int i, int j)
        {
            if (i == j) return i;
            int k = split[i, j];
            int left = Emit(i, k), right = Emit(k + 1, j);
            if (i != 0 || j != n - 1) bytes += size[i] * size[j + 1] * sizeof(float);
            steps.Add(new(left, right));
            return n + steps.Count - 1;
        }
    }

    private static InvalidDataException Invalid() =>
        new("Invalid contraction shapes, axis, type or intermediate size.");
}
