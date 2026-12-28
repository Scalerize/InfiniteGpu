namespace InfiniteGPU.Compute.Operators;

/// <summary>One projection of a selection by rank. The two projections share the same ordering.
/// When NaNs are ordered last in ascending order, they precede all numbers in descending order.</summary>
public sealed record RankedSelection : PortableOperation
{
    public long Axis { get; }
    public int Count { get; }
    public bool Largest { get; }
    public bool Sorted { get; }
    public bool NaNsHigh { get; }
    public bool Indices { get; }

    public RankedSelection(long axis, int count, bool largest = true, bool sorted = true,
        bool nanHigh = false, bool indices = false) : base(OperationKind.TopK)
    {
        if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
        Axis = axis;
        Count = count;
        Largest = largest;
        Sorted = sorted;
        NaNsHigh = nanHigh;
        Indices = indices;
    }

    public override bool Accepts(int inputs) => inputs == 1;
    public RankedSelection IndexResult() => new(Axis, Count, Largest, Sorted, NaNsHigh, true);

    public int Dimension(int rank)
    {
        long index = Axis < 0 ? Axis + rank : Axis;
        return index >= 0 && index < rank ? (int)index : throw new InvalidDataException("Invalid selection axis.");
    }

    public long[] OutputShape(ReadOnlySpan<long> shape)
    {
        int axis = Dimension(shape.Length);
        if (Count > shape[axis]) throw new InvalidDataException("Selection exceeds the input extent.");
        long[] output = shape.ToArray();
        output[axis] = Count;
        return output;
    }

    // Account for an unrequested output, the selection keys and explicit constants in the compiled graph.
    public long Workspace(int inputBytes, int outputBytes, bool paired)
    {
        long n = inputBytes / sizeof(float);
        long k = outputBytes / (Indices ? sizeof(long) : sizeof(float));
        long hidden = paired ? 0 : k * (Indices ? sizeof(float) : sizeof(long));
        return sizeof(long) + hidden + (NaNsHigh
            ? n * (3 * sizeof(double) + 2) + k * sizeof(double) + 2 * sizeof(double)
            : 0);
    }
}
