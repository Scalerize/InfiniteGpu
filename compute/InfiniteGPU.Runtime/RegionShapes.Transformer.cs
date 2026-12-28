using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public static partial class RegionShapes
{
    /// <summary>The required scale of an ONNX normalization without trainable parameters.</summary>
    public static TensorSpec UnitScale(Normalization op, TensorSpec input)
    {
        if (op.HasScale || input.Type != ScalarType.Float32) throw Invalid();
        var dims = input.Dimensions.AsSpan();
        return new(input.Type, dims[Axis(op.Axis, dims.Length)..]);
    }

    private static TensorSpec Normalize(Normalization op, TensorSpec[] inputs)
    {
        var source = inputs[0];
        var dims = source.Dimensions.AsSpan();
        int axis = Axis(op.Axis, dims.Length);
        var expected = op.Kind == OperationKind.BatchNormalization ? dims.Slice(1, 1) : dims[axis..];
        for (int i = 1; i < inputs.Length; ++i)
            if (!inputs[i].Dimensions.AsSpan().SequenceEqual(expected)) throw Invalid();
        if (op.Projection != 0)
        {
            long[] shape = dims.ToArray();
            shape.AsSpan(axis).Fill(1);
            return new(source.Type, shape);
        }
        return source;
    }

    private static TensorSpec Gather(GatherOperation op, TensorSpec x, TensorSpec indices)
    {
        if (indices.Type != ScalarType.Int64 || x.Type != ScalarType.Float32 &&
            (op.Kind != OperationKind.Gather || x.Type is not (ScalarType.Int32 or ScalarType.Int64))) throw Invalid();
        var dims = x.Dimensions.AsSpan();
        var at = indices.Dimensions.AsSpan();
        int axis = Axis(op.Axis, dims.Length);
        if (op.Kind == OperationKind.Gather)
            return new(x.Type, [.. dims[..axis], .. at, .. dims[(axis + 1)..]]);
        if (at.Length != dims.Length) throw Invalid();
        for (int i = 0; i < dims.Length; ++i)
            if (i != axis && at[i] > dims[i]) throw Invalid();
        return new(x.Type, at);
    }

    /// <summary>Shape of the updates after expanding a whole-axis index or scalar value.</summary>
    public static TensorSpec ScatterWindow(IndexedOperation op, TensorSpec data, TensorSpec indices)
    {
        var dims = data.Dimensions.AsSpan();
        var selected = indices.Dimensions.AsSpan();
        if (op.Kind != OperationKind.ScatterElements || data.Type != ScalarType.Float32 ||
            indices.Type != ScalarType.Int64 || dims.IsEmpty) throw Invalid();
        int axis = Axis(op.Axis, dims.Length);
        if (op.AxisVector)
        {
            if (selected.Length != 1) throw Invalid();
            var shape = dims.ToArray();
            shape[axis] = selected[0];
            // Validate the expanded Int64 index before constructing the FP32 view.
            if (data.Bytes / dims[axis] * selected[0] > int.MaxValue / 2) throw Invalid();
            return new TensorSpec(data.Type, shape);
        }
        if (selected.Length != dims.Length) throw Invalid();
        for (int i = 0; i < dims.Length; i++)
            if (i != axis && selected[i] > dims[i]) throw Invalid();
        return new TensorSpec(data.Type, selected);
    }

    private static TensorSpec Indexed(IndexedOperation op, TensorSpec[] args)
    {
        var data = args[0];
        var dims = data.Dimensions.AsSpan();
        var indices = args[1].Dimensions.AsSpan();
        if (data.Type != ScalarType.Float32 || args[1].Type != ScalarType.Int64 ||
            dims.IsEmpty || indices.IsEmpty) throw Invalid();
        if (op.Kind == OperationKind.ScatterElements)
        {
            var window = ScatterWindow(op, data, args[1]);
            if (op.ScalarUpdate ? args[2].Type != data.Type || !args[2].Dimensions.IsEmpty :
                !window.Matches(args[2])) throw Invalid();
            return data;
        }

        int batch = op.BatchDimensions;
        if (op.CoordinateColumns > 0)
        {
            int width = op.CoordinateColumns;
            if (width > dims.Length || indices.Length > 8 || args[1].Bytes > int.MaxValue / width) throw Invalid();
            for (int c = 2; c <= width; ++c)
                if (!args[c].Matches(args[1])) throw Invalid();
            var slice = new TensorSpec(data.Type, [.. indices, .. dims[width..]]);
            if (op.Kind == OperationKind.GatherND) return slice;
            if (!slice.Matches(args[^1])) throw Invalid();
            return data;
        }
        if (batch >= dims.Length || batch >= indices.Length || !dims[..batch].SequenceEqual(indices[..batch]) ||
            indices[^1] > dims.Length - batch) throw Invalid();
        var selected = new TensorSpec(data.Type, [.. indices[..^1], .. dims[(batch + (int)indices[^1])..]]);
        if (op.Kind == OperationKind.GatherND) return selected;
        if (!selected.Matches(args[2])) throw Invalid();
        return data;
    }

    private static TensorSpec Transform(ShapeTransform op, TensorSpec x)
    {
        var dims = x.Dimensions.AsSpan();
        var parameters = op.Parameters.AsSpan();
        if (op.Kind == OperationKind.Expand)
        {
            foreach (long axis in parameters) if (axis < 1) throw Invalid();
            return new(x.Type, Broadcast(dims, parameters));
        }
        if (op.Kind == OperationKind.Reshape)
        {
            long[] shape = parameters.ToArray();
            int infer = -1;
            long count = 1;
            for (int i = 0; i < shape.Length; ++i)
            {
                if (shape[i] == 0) shape[i] = i < dims.Length ? dims[i] : throw Invalid();
                if (shape[i] == -1 && infer < 0) infer = i;
                else if (shape[i] > 0) count = checked(count * shape[i]);
                else throw Invalid();
            }
            long elements = Product(dims);
            if (infer < 0 ? count != elements : elements % count != 0) throw Invalid();
            if (infer >= 0) shape[infer] = elements / count;
            return new(x.Type, shape);
        }

        bool insert = op.Kind == OperationKind.Unsqueeze;
        int rank = insert ? dims.Length + parameters.Length : dims.Length;
        if (rank > 32) throw Invalid();
        Span<bool> axes = stackalloc bool[rank];
        axes.Clear();
        foreach (long value in parameters)
        {
            int axis = Axis(value, rank);
            if (axes[axis] || !insert && dims[axis] != 1) throw Invalid();
            axes[axis] = true;
        }
        Span<long> result = stackalloc long[rank];
        int source = 0, target = 0;
        for (int i = 0; i < rank; ++i)
            if (insert) result[target++] = axes[i] ? 1 : dims[source++];
            else if (!axes[i] && (!parameters.IsEmpty || dims[i] != 1)) result[target++] = dims[i];
        return new(x.Type, result[..target]);
    }
}
