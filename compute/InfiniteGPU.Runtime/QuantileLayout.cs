using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed class QuantileLayout
{
    public TensorSpec Output { get; }
    public int Rows { get; }
    public int Width { get; }
    public int Queries { get; }
    public ImmutableArray<long> Permutation { get; }
    public long Workspace { get; }
    public long Work { get; }

    public QuantileLayout(TensorQuantile op, TensorSpec input, TensorSpec probabilities)
    {
        var shape = input.Dimensions;
        if (input.Type != ScalarType.Float32 || probabilities.Type != ScalarType.Float32 ||
            probabilities.Dimensions.Length > 1)
            throw new InvalidDataException("Expected FP32 samples and scalar or vector probabilities.");
        int rank = shape.Length;
        long dim = op.Axis ?? -1;
        if (dim < 0) dim += Math.Max(1, rank);
        if (dim < 0 || dim >= Math.Max(1, rank)) throw new InvalidDataException("Invalid quantile axis.");
        int count = input.Bytes / sizeof(float);
        Width = op.Axis == null || rank == 0 ? count : (int)shape[(int)dim];
        if (Width > 1 << 24) throw new NotSupportedException("The selected quantile axis exceeds FP32 index precision.");
        Rows = count / Width;
        Queries = probabilities.Bytes / sizeof(float);
        List<long> output = [.. probabilities.Dimensions];
        List<long> order = [];
        for (int i = 0; i < rank; ++i)
        {
            if (op.Axis != null && i != dim)
            {
                output.Add(shape[i]);
                order.Add(i);
            }
            else if (op.KeepDimensions) output.Add(1);
        }
        if (op.Axis != null && dim + 1 < rank) order.Add(dim);
        else order.Clear();
        Permutation = [.. order];
        Output = new(ScalarType.Float32, [.. output]);
        long answers = Output.Bytes / sizeof(float);
        // Account for sorting keys and indices, NaN masks, count reductions, gather
        // coordinates and both branches of the stable interpolation, including views.
        Workspace = (long)count * (6 * sizeof(float) + sizeof(long) + sizeof(bool)) +
            (long)Rows * (5 * sizeof(float) + sizeof(bool)) + probabilities.Bytes +
            answers * (17 * sizeof(float) + 2 * sizeof(long) + sizeof(bool)) +
            (8 + output.Count) * sizeof(long) + 6 * sizeof(float);
        Work = (long)count * (9 + System.Numerics.BitOperations.Log2((uint)Width)) + answers * 26;
    }
}
