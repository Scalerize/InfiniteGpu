using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Runtime.LiteRT;

internal static partial class LiteModel
{
    private static void WriteReduction(LiteWriter writer, Reduction reduction, TensorSpec source,
        TensorSpec result, int input, int output)
    {
        int rank = source.Dimensions.Length;
        int[] axes = reduction.Axes.IsEmpty ? [.. Enumerable.Range(0, rank)] :
            [.. reduction.Axes.Select(i => checked((int)(i < 0 ? i + rank : i)))];
        var code = reduction.Kind switch
        {
            ReduceMean => 40, ReduceMax => 82, ReduceMin => 89, ReduceProd => 81,
            ReduceSum or ReduceL1 or ReduceL2 or ReduceLogSum or ReduceLogSumExp or ReduceSumSquare => 74,
            _ => throw Unsupported(reduction)
        };
        bool keep = reduction.KeepDimensions;
        int shift = -1;
        if (reduction.Kind is ReduceL1 or ReduceL2 or ReduceSumSquare)
        {
            int transformed = writer.Value(source);
            var transform = reduction.Kind == ReduceL1
                ? new LiteBuiltin(101, LiteOptions.Abs) : new LiteBuiltin(92, LiteOptions.Square);
            writer.Operator(transform, [input], transformed, null);
            input = transformed;
        }
        else if (reduction.Kind == ReduceLogSumExp)
        {
            var d = source.Dimensions.ToArray();
            foreach (int axis in axes) d[axis] = 1;
            var maxShape = new TensorSpec(source.Type, d);
            int maximum = writer.Value(maxShape);
            writer.Operator(new(82, LiteOptions.Reducer, Flag: true), [input], maximum, axes);
            // Shift by a finite maximum only. An all-negative-infinity slice must return -Inf.
            int abs = writer.Value(maxShape);
            writer.Operator(new(101, LiteOptions.Abs), [maximum], abs, null);
            int finite = writer.Value(new(ScalarType.Bool, d));
            writer.Operator(Comparison(Less), [abs, writer.Scalar(float.PositiveInfinity)], finite, null);
            shift = writer.Value(maxShape);
            writer.Operator(new(123, LiteOptions.SelectV2), [finite, maximum, writer.Scalar(0)], shift, null);
            int delta = writer.Value(source);
            writer.Operator(new(41, LiteOptions.Sub), [input, shift], delta, null);
            input = writer.Value(source);
            writer.Operator(new(47, LiteOptions.Exp), [delta], input, null);
            if (!keep) shift = Reshape(writer, shift, result);
        }
        int reduced = reduction.Kind is ReduceL2 or ReduceLogSum or ReduceLogSumExp ? writer.Value(result) : output;
        writer.Operator(new(code, LiteOptions.Reducer, Flag: keep), [input], reduced, axes);
        if (reduced == output) return;
        int final = shift < 0 ? output : writer.Value(result);
        writer.Operator(new(reduction.Kind == ReduceL2 ? 75 : 73), [reduced], final, null);
        if (shift >= 0) writer.Operator(new(0, LiteOptions.Add), [final, shift], output, null);
    }

    private static void WriteAggregate(LiteWriter writer, TensorRegion region, RegionStep step, int output)
    {
        var inputs = step.Inputs;
        var result = region.Values[output];
        var op = step.Operation.Kind;
        if (inputs.Length == 1)
        {
            Reshape(writer, inputs[0], result, output);
            return;
        }
        int last = op == Mean ? writer.Value(result) : output;
        if (op is Sum or Mean && inputs.All(index => result.Matches(region.Values[index])))
        {
            writer.Operator(new(106, LiteOptions.AddN), inputs.AsSpan(), last, null);
        }
        else
        {
            var kernel = op switch
            {
                Sum or Mean => new LiteBuiltin(0, LiteOptions.Add),
                Max => new LiteBuiltin(55, LiteOptions.MaximumMinimum),
                Min => new LiteBuiltin(57, LiteOptions.MaximumMinimum),
                _ => throw Unsupported(step.Operation)
            };
            var shape = region.Values[inputs[0]];
            int accumulator = inputs[0];
            for (int i = 1; i < inputs.Length; ++i)
            {
                shape = Broadcast(shape, region.Values[inputs[i]]);
                int next = i == inputs.Length - 1 ? last : writer.Value(shape);
                writer.Operator(kernel, [accumulator, inputs[i]], next, null);
                accumulator = next;
            }
        }
        if (last != output) writer.Operator(new(42, LiteOptions.Div), [last, writer.Scalar(inputs.Length)], output, null);
    }

    // Intermediate shapes may be smaller than the final result of a three-way broadcast.
    private static TensorSpec Broadcast(TensorSpec a, TensorSpec b)
    {
        var x = a.Dimensions;
        var y = b.Dimensions;
        Span<long> d = stackalloc long[Math.Max(x.Length, y.Length)];
        for (int i = 1; i <= d.Length; i++)
            d[^i] = Math.Max(i <= x.Length ? x[^i] : 1, i <= y.Length ? y[^i] : 1);
        return new(a.Type, d);
    }
}
