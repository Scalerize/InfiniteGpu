namespace InfiniteGPU.Compute.Operators;

/// <summary>FP32 losses over dense, matched samples. Cosine and triplet reduce
/// the feature axis first. Other losses apply the reduction to all elements.</summary>
public sealed record SampleLoss : PortableOperation
{
    public LossReduction Reduction { get; }
    public float Margin { get; }
    public float Epsilon { get; }
    public bool LogTarget { get; }
    public bool LogInput { get; }
    public bool Full { get; }
    public bool Swap { get; }
    public bool Embeddings => Kind is OperationKind.CosineEmbeddingLoss or OperationKind.TripletMarginLoss;
    public bool Gradient => Kind == OperationKind.SoftMarginGradient;

    public static bool Supports(OperationKind kind) =>
        kind is >= OperationKind.BinaryLogitsLoss and <= OperationKind.TripletMarginLoss;

    public SampleLoss(OperationKind kind, LossReduction reduction, float margin = 0, float epsilon = 0,
        bool logTarget = false, bool logInput = false, bool full = false, bool swap = false) : base(kind)
    {
        if (!Supports(kind) || !Enum.IsDefined(reduction) || !float.IsFinite(margin) ||
            !float.IsFinite(epsilon) || epsilon < 0 ||
            kind == OperationKind.TripletMarginLoss && margin <= 0 ||
            kind is not (OperationKind.HingeEmbeddingLoss or OperationKind.MarginRankingLoss or
                OperationKind.CosineEmbeddingLoss or OperationKind.TripletMarginLoss) && margin != 0 ||
            kind is not (OperationKind.PoissonLoss or OperationKind.TripletMarginLoss) && epsilon != 0 ||
            logTarget && kind != OperationKind.KullbackLeiblerLoss ||
            (logInput || full) && kind != OperationKind.PoissonLoss ||
            swap && kind != OperationKind.TripletMarginLoss)
            throw new InvalidDataException("Invalid sample loss configuration.");
        (Reduction, Margin, Epsilon) = (reduction, margin, epsilon);
        (LogTarget, LogInput, Full, Swap) = (logTarget, logInput, full, swap);
    }

    public override bool Accepts(int inputs) => inputs == (Kind is OperationKind.SoftMarginGradient or
        OperationKind.MarginRankingLoss or OperationKind.CosineEmbeddingLoss or OperationKind.TripletMarginLoss ? 3 : 2);
}
