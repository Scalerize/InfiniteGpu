using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Repeated channel bands of a recurrent projection. Each rank takes
/// the same fractional interval in the features, gates and state parameters.</summary>
internal readonly record struct ProjectionBands(int Width, int Tiles = 1, int WideBands = 0)
{
    internal static ProjectionBands For(TransformerShape model, TensorComponent component)
    {
        if (component == TensorComponent.StateInput) return new(checked(2 * model.Expansion), 2);
        if (component == TensorComponent.StateFilter) return new(model.Expansion);
        if (component == TensorComponent.HybridInput) return new(checked(3 * model.Width), 3);
        if (component is TensorComponent.HybridFilter or TensorComponent.HybridOutput) return new(model.Width);

        // Raw value heads in a key group are consecutive. Ungrouped GGUF
        // exports tile all key heads once per value.
        var delta = model.Delta!;
        int group = delta.ValueHeads / delta.KeyHeads;
        int tiles = delta.RawParameters || delta.GroupedProjections ? 1 : group;
        return component switch
        {
            TensorComponent.DeltaJoint when delta.GroupedProjections => new(delta.ConvWidth + delta.ValueWidth),
            TensorComponent.DeltaJoint => Joint(2),
            TensorComponent.DeltaQkv => Joint(1),
            TensorComponent.DeltaRates => new(2 * delta.ValueHeads, delta.GroupedProjections ? 1 : 2 * tiles),
            TensorComponent.DeltaRate => new(delta.ValueHeads, tiles),
            TensorComponent.DeltaValue or TensorComponent.DeltaOutput => new(delta.ValueWidth, tiles),
            _ => throw TensorSource.Invalid()
        };

        // The convolution and separate QKV always use Q, K, V order,
        // even when a joint input projection groups the channels per key.
        ProjectionBands Joint(int values) => new(delta.ConvWidth + (values - 1) * delta.ValueWidth,
            2 + values * group, group > 1 && tiles == 1 ? values : 0);
    }

    internal TensorWindow Window(long[] dimensions, int total, int first, int count, bool columns)
    {
        if (count == total) return default;
        if (Tiles == 1 && dimensions.Length != 3)
            return columns && dimensions.Length > 1 ? TensorWindow.Inputs(dimensions, total, first, count) :
                TensorWindow.Outputs(dimensions, total, first, count);
        int axis = columns ? dimensions.Length - 1 : 0;
        if (dimensions.Length is < 1 or > 3 || dimensions[axis] % Tiles != 0) throw TensorSource.Invalid();
        var cut = TensorWindow.Project(dimensions[axis] / Tiles, total, first, count);
        if (!columns) return cut with { Outer = this };
        if (WideBands != 0) throw TensorSource.Invalid();
        return new(0, 0, cut.FirstRow, cut.Rows, ColumnPlanes: Tiles);
    }

    // Two small key-width bands (Q and K) followed by V and possibly Z.
    // A view needs at most four ranges irrespective of the hidden width.
    internal TensorPart[] Parts(long start, long skip, long stride, long count)
    {
        if (WideBands is < 1 or > 2 || (Tiles - 2) % WideBands != 0) throw TensorSource.Invalid();
        int group = (Tiles - 2) / WideBands;
        var parts = new TensorPart[2 + WideBands];
        checked
        {
            parts[0] = new(start, count);
            parts[1] = new(start + stride, count);
            for (int i = 0; i < WideBands; ++i)
                parts[i + 2] = new(start + (2L + i * group) * stride + (group - 1L) * skip, group * count);
        }
        return parts;
    }
}
