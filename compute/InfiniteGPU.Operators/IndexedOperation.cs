namespace InfiniteGPU.Compute.Operators;

public enum ScatterReduction { None, Add, Mul, Min, Max }

/// <summary>Gather by coordinate tuples or copy a tensor and apply indexed updates.</summary>
public sealed record IndexedOperation : PortableOperation
{
    public int BatchDimensions { get; }
    public long Axis { get; }
    public ScatterReduction Reduction { get; }
    // AxisVector addresses entire slices. ScalarUpdate fills each selected
    // position with the same value. ONNX uses per-element indices and updates.
    public bool AxisVector { get; }
    public bool ScalarUpdate { get; }
    public bool AllowNegative { get; }
    // A tensor-list index supplies each coordinate as a separate Int64 tensor.
    // Zero retains the native ONNX tuple layout.
    public int CoordinateColumns { get; private init; }

    public static IndexedOperation Columns(OperationKind kind, int columns,
        ScatterReduction reduction = ScatterReduction.None)
    {
        if (columns is < 1 or > 8 || kind is not (OperationKind.GatherND or OperationKind.ScatterND) ||
            reduction is not (ScatterReduction.None or ScatterReduction.Add))
            throw new InvalidDataException("Invalid coordinate list.");
        return new(kind, reduction: reduction) { CoordinateColumns = columns };
    }

    public IndexedOperation(OperationKind kind, int batchDimensions = 0, long axis = 0,
        ScatterReduction reduction = ScatterReduction.None, bool axisVector = false,
        bool scalarUpdate = false, bool allowNegative = true) : base(kind)
    {
        if (kind is not (OperationKind.GatherND or OperationKind.ScatterND or OperationKind.ScatterElements) ||
            !Enum.IsDefined(reduction) || batchDimensions is < 0 or > 31 ||
            kind != OperationKind.GatherND && batchDimensions != 0 ||
            kind != OperationKind.ScatterElements && (axis != 0 || axisVector || scalarUpdate || !allowNegative) ||
            kind == OperationKind.GatherND && reduction != ScatterReduction.None)
            throw new InvalidDataException("Invalid indexed operation.");
        BatchDimensions = batchDimensions;
        Axis = axis;
        Reduction = reduction;
        AxisVector = axisVector;
        ScalarUpdate = scalarUpdate;
        AllowNegative = allowNegative;
    }

    public override bool Accepts(int inputs) =>
        inputs == Math.Max(1, CoordinateColumns) + (Kind == OperationKind.GatherND ? 1 : 2);
}
