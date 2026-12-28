namespace InfiniteGPU.Compute.Operators;

/// <summary>Fixed-size subset of NonMaxSuppression. Exactly one winner must survive per class.
/// Once the first candidate has been selected there is no further overlap test.</summary>
public sealed record TopDetection : PortableOperation
{
    public bool CenterBoxes { get; }
    public float? OverlapThreshold { get; }
    public float? ScoreThreshold { get; }

    public TopDetection(bool centerBoxes = false, float? overlapThreshold = null, float? scoreThreshold = null)
        : base(OperationKind.NonMaxSuppression)
    {
        if (overlapThreshold is float overlap && !(overlap >= 0 && overlap <= 1))
            throw new ArgumentOutOfRangeException(nameof(overlapThreshold));
        if (scoreThreshold is float score && (!float.IsFinite(score) || float.IsSubnormal(score)))
            throw new ArgumentOutOfRangeException(nameof(scoreThreshold));
        CenterBoxes = centerBoxes;
        OverlapThreshold = overlapThreshold;
        ScoreThreshold = scoreThreshold;
    }

    public override bool Accepts(int inputs) => inputs == 2;
}
