using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Runtime;

/// <summary>Conservative bytes of intermediate FP32 samples, per-embedding values,
/// boolean masks and constants. The final reduction or derivative is a region value.</summary>
public readonly record struct SampleLossLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public SampleLossLayout(SampleLoss op, IReadOnlyList<TensorSpec> inputs)
    {
        if (!op.Accepts(inputs.Count) || inputs.Any(x => x.Type != ScalarType.Float32)) throw Invalid();
        int first = op.Gradient ? 1 : 0;
        var sample = inputs[first];
        var dims = sample.Dimensions.AsSpan();
        if (op.Embeddings && dims.Length is not (1 or 2)) throw Invalid();
        var items = op.Embeddings ? new TensorSpec(sample.Type, dims[..^1]) : sample;
        for (int i = first + 1; i < inputs.Count; ++i)
        {
            var expected = op.Kind == CosineEmbeddingLoss && i == 2 ? items : sample;
            if (!expected.Matches(inputs[i])) throw Invalid();
        }
        var objective = op.Reduction == LossReduction.None ? items : new TensorSpec(sample.Type, []);
        if (op.Gradient && !inputs[0].Matches(objective)) throw Invalid();
        Output = op.Gradient ? sample : objective;
        bool mean = op.Reduction == LossReduction.Mean;
        var (dense, rows, masks, constants) = op.Kind switch
        {
            BinaryLogitsLoss => (5, 0, 0, 1),
            SoftMarginLoss => (10, 0, 2, 1),
            SoftMarginGradient => (mean ? 8 : 7, 0, 0, mean ? 2 : 1),
            HingeEmbeddingLoss => (5, 0, 2, 4),
            MarginRankingLoss => (5, 0, 0, 2),
            KullbackLeiblerLoss => op.LogTarget ? (3, 0, 0, 0) : (5, 0, 1, 1),
            PoissonLoss => ((op.LogInput ? 3 : 4) + (op.Full ? 9 : 0), 0, op.Full ? 1 : 0,
                (op.LogInput ? 0 : 1) + (op.Full ? 4 : 0)),
            CosineEmbeddingLoss => (3, 14, 2, 5),
            TripletMarginLoss => op.Swap ? (6, 7, 0, 3) : (4, 5, 0, 3),
            _ => throw Invalid()
        };
        Workspace = (long)dense * sample.Bytes + (long)rows * items.Bytes + (long)masks * items.Bytes / sizeof(float)
            + constants * sizeof(float) + (op.Embeddings ? sizeof(long) : 0);
        Work = ((long)(dense + (op.Embeddings ? 3 : 0)) * sample.Bytes +
            (long)(rows + masks + 1) * items.Bytes) / sizeof(float);
    }

    private static InvalidDataException Invalid() =>
        new("Invalid sample loss shape, label, cotangent or data type.");
}
