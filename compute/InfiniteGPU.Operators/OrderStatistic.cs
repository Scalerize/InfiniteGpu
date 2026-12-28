namespace InfiniteGPU.Compute.Operators;

/// <summary>One projection of a lower median, frequency mode or one-based order statistic on an axis.</summary>
public sealed record OrderStatistic : PortableOperation
{
    public long Axis { get; }
    public long? K { get; }
    public bool KeepDimensions { get; }
    public bool IgnoreNaN { get; }
    public bool Indices { get; }
    public bool Mode { get; }

    public OrderStatistic(long axis, long? k, bool keepDimensions, bool ignoreNaN, bool indices, bool mode = false)
        : base(OperationKind.OrderStatistics)
    {
        if (k is < 1 or > int.MaxValue || k != null && ignoreNaN || mode && (k != null || ignoreNaN))
            throw new InvalidDataException("Invalid order statistic.");
        Axis = axis;
        K = k;
        KeepDimensions = keepDimensions;
        IgnoreNaN = ignoreNaN;
        Indices = indices;
        Mode = mode;
    }

    public override bool Accepts(int inputs) => inputs == 1;
    public bool Follows(OrderStatistic values) =>
        Indices && !values.Indices && Axis == values.Axis && K == values.K &&
        IgnoreNaN == values.IgnoreNaN && Mode == values.Mode && KeepDimensions == values.KeepDimensions;
}
