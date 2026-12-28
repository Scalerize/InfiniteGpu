using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Move the indexed axis to the front for ScatterND. One index
/// per selected row is sufficient, whatever the size of the trailing planes.</summary>
public readonly record struct SliceUpdateLayout
{
    public TensorSpec Output { get; }
    public long First { get; }
    public long LastExclusive { get; }
    public int Axis { get; }
    public long Workspace { get; }
    public long Work { get; }

    public SliceUpdateLayout(SliceUpdate op, IReadOnlyList<TensorSpec> inputs)
    {
        Output = new(ScalarType.Float32, op.Dimensions.AsSpan());
        var selection = op.Selection;
        var shape = op.Dimensions.AsSpan();
        Axis = (int)selection.Axes[0];
        var updates = new TensorSpec(ScalarType.Float32, selection.OutputShape(shape));
        if (!op.Accepts(inputs.Count) || !op.ZeroBase && !inputs[0].Matches(Output) || !inputs[^1].Matches(updates))
            throw new InvalidDataException("A slice update must exactly match the selected shape and element type.");
        long count = selection.RemoveAxis ? 1 : updates.Dimensions[Axis];
        long start = selection.Starts[0];
        First = Math.Max(0, start < 0 ? start + shape[Axis] : start);
        LastExclusive = checked(First + selection.Steps[0] * (count - 1) + 1);
        if (LastExclusive > shape[Axis] || count > int.MaxValue / sizeof(long))
            throw new InvalidDataException("Slice update indices exceed the target dimension or storage limit.");

        // Scalar selection uses a single coordinate. A strided range has
        // three scalar constants, an axis vector, and two index views.
        Workspace = sizeof(long) * (selection.RemoveAxis ? 1L : 4 + 2 * count);
        if (op.ZeroBase) Workspace += (long)Output.Bytes + shape.Length * sizeof(long);
        if (Axis != 0)
        {
            if (!op.ZeroBase) Workspace += Output.Bytes;
            if (!selection.RemoveAxis) Workspace += updates.Bytes;
            Workspace += Output.Bytes;
        }
        Work = (Output.Bytes + (long)updates.Bytes + Workspace) / sizeof(float);
    }
}
