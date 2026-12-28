using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Training-only dense N,C,... geometry. Running statistics are immutable inputs.</summary>
public readonly record struct BatchStatisticsLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public BatchStatisticsLayout(BatchStatistics op, IReadOnlyList<TensorSpec> inputs, int? first = null)
    {
        if (!op.Accepts(inputs.Count) || first is int p && (p < 0 || p >= op.Projection))
            throw new InvalidDataException("Unexpected batch statistics operands.");
        var x = inputs[0];
        int rank = x.Dimensions.Length;
        if (x.Type != ScalarType.Float32 || rank < 2 || x.Bytes / sizeof(float) / x.Dimensions[1] < 2 ||
            op.Backward && !x.Matches(inputs[1]))
            throw new InvalidDataException("Expected a complete FP32 training batch with at least two samples per channel.");
        var channel = new TensorSpec(ScalarType.Float32, [x.Dimensions[1]]);
        for (int i = op.Backward ? 2 : 1; i < inputs.Count; ++i)
            if (!channel.Matches(inputs[i])) throw new InvalidDataException("Invalid batch statistics or affine parameters.");
        Output = op.Projection == 0 ? x : channel;
        long bytes = x.Bytes, vector = channel.Bytes, axes = (rank - 1L) * sizeof(long);
        long affine = rank * sizeof(long);
        if (!op.Backward)
        {
            long mean = first.HasValue ? 0 : vector + axes;
            // A standalone running variance needs the centered sum of squares.
            // An earlier normalized result or inverse already owns these intermediates.
            bool varianceKnown = first is 0 or 2;
            long blend = 3 * vector + 2 * sizeof(float);
            long center = 2 * bytes + vector;
            Workspace = op.Projection switch
            {
                0 => 4 * bytes + 6 * vector + axes + affine + sizeof(float),
                1 => mean,
                3 => mean + blend,
                4 => mean + blend + (varianceKnown ? 0 : center),
                _ when first == 0 => vector,
                _ => mean + 2 * bytes + 4 * vector + sizeof(float)
            };
            Work = op.Projection switch
            {
                0 => (7 * bytes + 2 * vector) / sizeof(float),
                1 => first.HasValue ? 0 : bytes / sizeof(float),
                3 => (mean == 0 ? 0 : bytes / sizeof(float)) + 3 * vector / sizeof(float),
                4 => ((mean == 0 ? 0 : bytes) + (varianceKnown ? 0 : 3 * bytes) + 3 * vector) / sizeof(float),
                _ when first == 0 => vector / sizeof(float),
                _ => ((first.HasValue ? 3 : 4) * bytes + 3 * vector) / sizeof(float)
            };
            return;
        }
        bool shared = first.HasValue;
        long common = shared ? 0 : axes;
        Workspace = op.Projection switch
        {
            0 => 7 * bytes + 5 * vector + axes + affine,
            1 => (shared ? 0 : 2 * bytes + 2 * vector + affine) + bytes + common,
            _ => common
        };
        Work = bytes / sizeof(float) * (op.Projection switch { 0 => 10, 1 => shared ? 2 : 4, _ => 1 });
    }
}
