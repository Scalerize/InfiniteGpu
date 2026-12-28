namespace InfiniteGPU.Compute.Operators;

/// <summary>Logical dimensions of Y[..., M, N] = X[..., M, K] @ W[..., K, N].</summary>
public enum ProjectionAxis { Rows, Columns, Contracted }

/// <summary>Physical axes after transpose and vector promotion. An axis of -1 means the
/// operand is replicated, or that partial outputs must be summed. The adjoints below
/// describe reconstructing dense gradients from the corresponding disjoint intervals.</summary>
public readonly record struct ProjectionPartition
{
    public ProjectionAxis Axis { get; }
    public int InputAxis { get; }
    public int WeightAxis { get; }
    public int OutputAxis { get; }
    public int OutputRank { get; }
    public Exchange OutputExchange => OutputAxis < 0 ? Exchange.Sum : Exchange.Concatenate;
    public Exchange InputExchange => InputAxis < 0 ? Exchange.Broadcast : Exchange.Split;
    public Exchange WeightExchange => WeightAxis < 0 ? Exchange.Broadcast : Exchange.Split;
    public Exchange InputGradient => InputExchange.Adjoint();
    public Exchange WeightGradient => WeightExchange.Adjoint();
    public Exchange OutputGradient => OutputExchange.Adjoint();

    private ProjectionPartition(ProjectionAxis axis, int input, int weight, int output, int outputRank)
    {
        Axis = axis;
        InputAxis = input;
        WeightAxis = weight;
        OutputAxis = output;
        OutputRank = outputRank;
    }

    /// <summary>A replicated bias contributes once to a reduced product. Free-axis
    /// shards retain the appropriate broadcast or sliced bias on each participant.</summary>
    public bool IncludesBias(int first)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(first);
        return OutputExchange != Exchange.Sum || first == 0;
    }

    /// <summary>Linear layers store their ordinary dense weights as [output, input].
    /// Packed formats and some fused projections instead store [input, output].</summary>
    public static ProjectionPartition Linear(ProjectionAxis axis, bool transposeWeight = true) =>
        TryAxes(2, 2, false, transposeWeight, axis, out var result) ? result :
            throw new ArgumentOutOfRangeException(nameof(axis));

    public static bool TryResolve(OperatorSchema schema, int inputRank, int weightRank, bool transposeInput,
        bool transposeWeight, ProjectionAxis axis, out ProjectionPartition partition)
    {
        partition = default;
        return schema is { Rule: PartitionRule.Projection, Effects: OperatorEffects.None } &&
            TryAxes(inputRank, weightRank, transposeInput, transposeWeight, axis, out partition);
    }

    private static bool TryAxes(int inputRank, int weightRank, bool transposeInput, bool transposeWeight,
        ProjectionAxis axis, out ProjectionPartition partition)
    {
        partition = default;
        if (inputRank < 1 || weightRank < 1 || transposeInput && inputRank < 2 || transposeWeight && weightRank < 2)
            return false;
        int rank = Math.Max(2, Math.Max(inputRank, weightRank)) - (inputRank == 1 ? 1 : 0) - (weightRank == 1 ? 1 : 0);
        switch (axis)
        {
            case ProjectionAxis.Rows when inputRank > 1:
                partition = new(axis, inputRank - (transposeInput ? 1 : 2), -1, rank - (weightRank == 1 ? 1 : 2), rank);
                return true;
            case ProjectionAxis.Columns when weightRank > 1:
                partition = new(axis, -1, weightRank - (transposeWeight ? 2 : 1), rank - 1, rank);
                return true;
            case ProjectionAxis.Contracted:
                partition = new(axis, inputRank - (transposeInput ? 2 : 1),
                    weightRank == 1 ? 0 : weightRank - (transposeWeight ? 1 : 2), -1, rank);
                return true;
            default:
                return false;
        }
    }
}
