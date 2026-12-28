namespace InfiniteGPU.Compute.Operators;

/// <summary>Gather the value at the first extremal index. A plain reduction can
/// disagree with that index in the presence of NaNs, signed zeros or ties.</summary>
public sealed record ExtremumValue : PortableOperation
{
    public IndexReduction Positions { get; }
    public bool Minimum => Positions.Kind == OperationKind.ArgMin;
    public bool BothValues { get; }

    public ExtremumValue(bool minimum, long? axis, bool keepDimensions, bool bothValues = false)
        : base(OperationKind.Extrema)
    {
        Positions = new IndexReduction(minimum ? OperationKind.ArgMin : OperationKind.ArgMax, axis, keepDimensions,
            preferNaN: true);
        BothValues = bothValues;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public long Workspace(int inputBytes, int valueBytes, int rank, bool indexIsOutput)
    {
        if (valueBytes > int.MaxValue / 2)
            throw new InvalidDataException("Extremum index tensor exceeds its addressable size.");
        int indices = valueBytes * 2;
        // GatherElements consumes an index of the source rank. The dimension
        // restored for the gather is removed again before the value is returned.
        long views = Positions is { Axis: not null, KeepDimensions: false }
            ? (long)indices + valueBytes + sizeof(long) : 0;
        return Positions.Workspace(inputBytes, indices, rank) + views + (indexIsOutput ? 0 : indices);
    }
}
