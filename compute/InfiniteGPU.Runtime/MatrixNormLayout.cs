using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Normalizes matrix axes before removing a dimension and charges for all outputs of the reduction graph.</summary>
public sealed class MatrixNormLayout
{
    public TensorSpec Output { get; }
    public int Axis { get; }
    public int ColumnAxis { get; }
    public long Workspace { get; }
    public long Work { get; }

    public MatrixNormLayout(PortableOperation op, TensorSpec input)
    {
        var dims = input.Dimensions;
        if (input.Type != ScalarType.Float32 || dims.Length < 2) throw Invalid();
        long cells = input.Bytes / sizeof(float);
        switch (op)
        {
            case ColumnNorm or NuclearNorm:
            {
                var (rowAxis, columnAxis, keep) = op switch
                {
                    ColumnNorm c => (c.Rows, c.Columns, c.KeepDimensions),
                    NuclearNorm n => (n.Rows, n.Columns, n.KeepDimensions),
                    _ => throw Invalid()
                };
                Axis = Resolve(rowAxis);
                int col = Resolve(columnAxis);
                if (col == Axis) throw Invalid();
                var shape = dims.Where((_, i) => keep || i != Axis && i != col).ToArray();
                if (keep) shape[Axis] = shape[col] = 1;
                Output = new(input.Type, shape);
                if (op is NuclearNorm)
                {
                    if (input.VariableAxis.HasValue) throw Invalid();
                    // Jacobi operates on a single FP64 matrix. It needs no vectors
                    // or sorted singular values when only their sum is requested.
                    ColumnAxis = col;
                    Workspace = checked(sizeof(double) * dims[Axis] * dims[col]);
                    Work = checked(512L * cells * Math.Min(dims[Axis], dims[col]));
                    if (Workspace > int.MaxValue) throw Invalid();
                    break;
                }
                ColumnAxis = col - (!keep && col > Axis ? 1 : 0);
                long sums = cells / dims[Axis], count = Output.Bytes / sizeof(float);
                // Axes, magnitudes, column sums, extremal and overall sums, NaN test.
                Workspace = 2 * sizeof(long) + input.Bytes + sums * sizeof(float) +
                    (2 * sizeof(float) + sizeof(bool)) * count;
                Work = 2 * cells + 2 * sums + 2 * count;
                break;
            }
            case SliceRenorm norm:
            {
                Axis = Resolve(norm.Axis);
                Output = input;
                // Axes, three typed scalar constants, lengths, adjusted lengths, ratios, mask and scale.
                Workspace = (dims.Length - 1) * sizeof(long) + 3 * sizeof(float) +
                    (4 * sizeof(float) + sizeof(bool)) * dims[Axis];
                Work = 3 * cells + 5 * dims[Axis];
                break;
            }
            default: throw Invalid();
        }

        int Resolve(long axis)
        {
            if (axis < 0) axis += dims.Length;
            return axis >= 0 && axis < dims.Length ? (int)axis : throw Invalid();
        }
    }

    private static InvalidDataException Invalid() =>
        new("Matrix normalizations require FP32, distinct valid axes and at least two dimensions.");
}
