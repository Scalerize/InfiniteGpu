using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Memory reserved before execution. A data-dependent axis may shrink all the way to zero.</summary>
internal readonly struct SelectionLayout
{
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal long Work { get; }

    internal SelectionLayout(DataSelection selection, TensorSpec[] inputs)
    {
        if (!selection.Accepts(inputs.Length)) throw Invalid();
        var input = inputs[0];
        var shape = input.Dimensions.AsSpan();
        int axis = selection.Axis is int index ? index < 0 ? index + shape.Length : index : -1;
        if (input.Type is not (ScalarType.Float32 or ScalarType.Int64 or ScalarType.Int32 or
            ScalarType.Bool or ScalarType.UInt8 or ScalarType.Int8) ||
            selection.Axis.HasValue && (uint)axis >= (uint)shape.Length) throw Invalid();
        long elements = 1;
        foreach (long dimension in shape) elements = checked(elements * dimension);
        long width = axis < 0 ? elements : shape[axis];
        int variable = Math.Max(0, axis);
        switch (selection.Kind)
        {
            case OperationKind.NonZero:
                // The scalar convention differs across runtimes. Keep that case on the source path.
                if (shape.Length == 0 || input.Type == ScalarType.Int8) throw Invalid();
                if (selection.View == SelectionView.CoordinateColumn)
                {
                    if ((uint)selection.Projection >= shape.Length) throw Invalid();
                    Output = TensorSpec.Selection(ScalarType.Int64, [elements], 0);
                    Workspace = checked((2 * elements + 1) * shape.Length * sizeof(long));
                    Work = checked(elements * (shape.Length + 1));
                    break;
                }
                bool rows = selection.View == SelectionView.CoordinateRows;
                Output = rows ? TensorSpec.Selection(ScalarType.Int64, [elements, shape.Length], 0)
                    : TensorSpec.Selection(ScalarType.Int64, SelectionLimits.Coordinates(shape.Length, elements), 1);
                Workspace = (rows ? 2L : 1L) * Output.Bytes;
                Work = elements;
                break;
            case OperationKind.Compress:
                if (inputs[1].Type != ScalarType.Bool) throw Invalid();
                long mask;
                if (selection.View == SelectionView.MaskGrid)
                {
                    if (!inputs[1].Dimensions.AsSpan().SequenceEqual(shape)) throw Invalid();
                    mask = elements;
                    Workspace = inputs[1].Bytes + sizeof(long);
                }
                else if (inputs[1].Dimensions is [long length]) mask = length;
                else throw Invalid();
                long limit = Math.Min(width, mask);
                Output = TensorSpec.Selection(input.Type, SelectionLimits.Filtered(shape, axis, limit), variable);
                Work = elements;
                break;
            case OperationKind.Unique:
                if (input.Type is not (ScalarType.Float32 or ScalarType.Int64 or ScalarType.Int8)) throw Invalid();
                if (selection.View == SelectionView.Consecutive)
                {
                    if (input.Type == ScalarType.Int8 || shape.IsEmpty) throw Invalid();
                    Output = selection.Projection switch
                    {
                        0 => TensorSpec.Selection(input.Type, SelectionLimits.Filtered(shape,axis,width),variable),
                        2 => new(ScalarType.Int64, axis < 0 ? shape : [width]),
                        3 => TensorSpec.Selection(ScalarType.Int64, [width], 0),
                        _ => throw Invalid()
                    };
                    // Bound every projection even if emitters ask only for counts:
                    // front-axis permutation, view, two shifted slices, equality,
                    // reduction, cumulative ordinals, starts and lengths.
                    Workspace = checked(6L * input.Bytes + 144L * width + 1024);
                    Work = checked(7L * elements + 13L * width);
                    break;
                }
                Output = selection.Projection switch
                {
                    0 => TensorSpec.Selection(input.Type, SelectionLimits.Filtered(shape, axis, width), variable),
                    2 => new(ScalarType.Int64, selection.View == SelectionView.InverseGrid ? shape : [width]),
                    _ => TensorSpec.Selection(ScalarType.Int64, [width], 0)
                };
                Workspace = SelectionLimits.DistinctWorkspace(elements, width, axis < 0 ? 0 : input.Bytes);
                // A request for only a secondary projection still computes the primary one.
                if (selection.Projection != 0) Workspace = checked(Workspace + input.Bytes);
                Work = checked((long)Math.Ceiling(SelectionLimits.DistinctWork(elements, width)));
                break;
            case OperationKind.NonMaxSuppression:
                if (input.Type != ScalarType.Float32 || shape is not [long n, long boxes, 4] ||
                    inputs[1].Type != ScalarType.Float32 || inputs[1].Dimensions is not [long m, long classes, long size] ||
                    n != m || size != boxes) throw Invalid();
                bool hasLimit = selection.Parameters.HasFlag(DetectionInputs.Limit);
                for (int i = 2; i < inputs.Length; ++i)
                    if (inputs[i].Dimensions is not ([] or [1]) ||
                        inputs[i].Type != (i == 2 && hasLimit ? ScalarType.Int64 : ScalarType.Float32)) throw Invalid();
                var bound = SelectionLimits.Detections(n, classes, boxes, hasLimit ? boxes : 0);
                Output = TensorSpec.Selection(ScalarType.Int64, [bound.Count, 3], 0);
                Workspace = SelectionLimits.DetectionWorkspace(bound.Count, bound.Boxes);
                Work = Math.Max(1L, checked(bound.Count * bound.Boxes));
                break;
            default:
                throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("Invalid selection types, axes or extents.");
}
