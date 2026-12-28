namespace InfiniteGPU.Compute.Operators;

/// <summary>FP32 scores (or log probabilities) with one Int64 class index per
/// sample and spatial position. A class weight, when supplied, has shape [C].</summary>
public sealed record ClassIndexLoss : PortableOperation
{
    public LossReduction Reduction { get; }
    public long? IgnoreIndex { get; }
    public bool Weighted { get; }
    public bool ReturnWeight { get; }
    // ONNX masks before negation. ATen writes a positive zero to ignored
    // cells. This distinction is observable on the unreduced tensor.
    public bool NegativeIgnoredZero { get; }
    public bool Logits => Kind == OperationKind.SoftmaxCrossEntropyLoss;
    public bool Gradient => Kind == OperationKind.NegativeLogLikelihoodGradient;
    public int Scores => Gradient ? 1 : 0;
    public int Labels => Scores + 1;
    public int Weights => Labels + 1;

    public ClassIndexLoss(OperationKind kind, LossReduction reduction, long? ignoreIndex = null,
        bool weighted = false, bool returnWeight = false, bool negativeIgnoredZero = false) : base(kind)
    {
        if (kind is not (OperationKind.NegativeLogLikelihoodLoss or OperationKind.SoftmaxCrossEntropyLoss or
                OperationKind.NegativeLogLikelihoodGradient) || !Enum.IsDefined(reduction) ||
            returnWeight && kind != OperationKind.NegativeLogLikelihoodLoss ||
            negativeIgnoredZero && (ignoreIndex == null || reduction != LossReduction.None) ||
            (returnWeight || Gradient) && reduction != LossReduction.Mean)
            throw new InvalidDataException("Invalid class-index loss or projection.");
        (Reduction, IgnoreIndex, Weighted, ReturnWeight) = (reduction, ignoreIndex, weighted, returnWeight);
        NegativeIgnoredZero = negativeIgnoredZero;
    }

    public override bool Accepts(int inputs) => inputs == (Gradient ? 4 : 2) + (Weighted ? 1 : 0);

    // Account for every materialized mask, safe index, gather, reduction and
    // constant in the opset-18 expansion. Result storage is charged separately.
    public long Workspace(int scoresBytes, int labelBytes, int rank)
    {
        long samples = labelBytes / sizeof(long);
        if (ReturnWeight)
            return (Weighted ? 28 : 24) + samples * (Weighted ? 19 : 7);
        // ignore_index, zero index, channel axis and zero FP32. Every path
        // needs a mask, sanitized labels and their rank-expanded indices.
        long common = 28 + samples * (17 + (Weighted ? 8 : 0));
        if (Gradient)
            return common + 2 * sizeof(float) + rank * sizeof(long) + scoresBytes + 8 * samples;
        long mean = Reduction == LossReduction.Mean
            ? (samples + (Weighted ? 2L : 3L)) * sizeof(float) : 0L;
        return common + 16 * samples + mean + (Logits ? scoresBytes : 0);
    }

    public long Work(int scoresBytes, int labelBytes)
    {
        long samples = labelBytes / sizeof(long);
        if (ReturnWeight) return samples * (Weighted ? 7 : 5);
        long perSample = 7 + (Weighted ? 2 : 0) + (Reduction == LossReduction.Mean ? 3 : 1);
        return samples * perSample + (Logits ? 5L : Gradient ? 2L : 0L) * (scoresBytes / sizeof(float));
    }
}
