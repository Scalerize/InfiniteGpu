namespace InfiniteGPU.Compute.Operators;

public enum BatchFunction { Statistics, Variance, Apply, Gather, GatherWeighted, ReduceGradient, ApplyGradient }

/// <summary>One phase of synchronized batch normalization. Running buffers are never consumed or mutated.</summary>
public sealed record BatchStage : PortableOperation
{
    public BatchFunction Function { get; }
    public int Projection { get; }
    public float Epsilon { get; }
    public int Count { get; }
    public int Ports => Function switch
    {
        BatchFunction.Apply or BatchFunction.ApplyGradient => 1,
        BatchFunction.ReduceGradient => 4,
        _ => 2
    };

    public BatchStage(BatchFunction function, int projection, float epsilon, int count) : base(
        function is BatchFunction.ReduceGradient or BatchFunction.ApplyGradient
            ? OperationKind.BatchNormalizationGradient : OperationKind.BatchNormalization)
    {
        Function = function;
        bool variance = function is BatchFunction.Statistics or BatchFunction.Gather or BatchFunction.GatherWeighted;
        if (!Enum.IsDefined(function) || (uint)projection >= Ports ||
            !float.IsFinite(epsilon) || (variance ? epsilon <= 0 : epsilon != 0) ||
            (function == BatchFunction.Gather ? count is < 1 or > 16777216 : count != 0))
            throw new InvalidDataException("Invalid batch statistics stage.");
        (Projection, Epsilon, Count) = (projection, epsilon, count);
    }

    public override bool Accepts(int inputs) => inputs == Function switch
    {
        BatchFunction.Gather => 3,
        BatchFunction.GatherWeighted => 4,
        BatchFunction.Apply or BatchFunction.ReduceGradient => 5,
        BatchFunction.ApplyGradient => 8,
        _ => 1
    };

    public bool Follows(BatchStage previous) => Projection > previous.Projection && Function == previous.Function &&
        Epsilon == previous.Epsilon && Count == previous.Count;
}
