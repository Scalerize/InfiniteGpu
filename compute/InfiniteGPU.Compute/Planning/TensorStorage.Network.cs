using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

internal readonly partial record struct TensorStorage
{
    private enum Axis { Heads, Keys, Neurons, Tokens }

    // One entry per distinct row geometry, irrespective of how many layers
    // or experts repeat it. The last row has no trailing bytes to discard.
    private readonly record struct Stripes(Axis Axis, int Units, long Stride)
    {
        internal long Extra(TensorSlice slice, long gaps, bool tied)
        {
            int count = Axis switch
            {
                Axis.Heads => slice.Heads,
                Axis.Keys => slice.KeyValueHeads,
                Axis.Tokens => tied && slice.Index == 0 ? 0 : slice.TokenCount,
                _ => slice.Neurons
            };
            if (count == 0 || count == Units) return 0;
            long gap = (long)((Int128)Stride * (Units - count) / Units);
            return gap >= TensorSource.SeparateGap ? 0 : checked(gap * gaps);
        }
    }

    /// <summary>Cold HTTP payload of native row-major archives. Excludes HTTP
    /// headers, checkpoint metadata and container padding. Never used as the
    /// disk allocation or the amount of useful model data.</summary>
    internal long NetworkBytes(TensorSlice slice)
    {
        checked
        {
            long bytes = Bytes(slice);
            if (DenseModel is { } model)
            {
                long unit = TokenGroup / model.Width;
                long rows = model.Absolute == null ? model.Width : 3L * model.Width;
                if (rows > TensorSource.SeparateRows)
                    bytes += new Stripes(Axis.Heads, model.Heads, unit * model.QueryWidth)
                        .Extra(slice, (rows - 1) * model.Layers, Tied);
                if (model.Width > TensorSource.SeparateRows)
                    bytes += new Stripes(Axis.Neurons, model.Expansion, unit * model.Expansion)
                        .Extra(slice, (model.Width - 1L) * model.Layers, Tied);
                return bytes;
            }
            foreach (var (stripe, gaps) in Gaps.AsSpan()) bytes += stripe.Extra(slice, gaps, Tied);
            return bytes;
        }
    }

    private static void IncludeGaps(Dictionary<Stripes, long> gaps, TransformerShape model, TensorComponent component,
        TensorShape tensor, GroupedPacking? format, long bytes)
    {
        var dims = tensor.Dimensions;
        if (dims.Length < 2 && !component.Banded() || component is TensorComponent.Leader or
            TensorComponent.Shared or TensorComponent.AttentionShared or TensorComponent.VocabularyShared) return;
        (Axis axis, int units) = component switch
        {
            _ when component.HeadAxis() => (Axis.Heads, model.Heads),
            TensorComponent.KeyValueRows => (Axis.Keys, model.KeyValueHeads),
            TensorComponent.VocabularyRows => (Axis.Tokens, model.Vocabulary),
            _ => (Axis.Neurons, model.Expansion)
        };
        bool columns = WeightLayout.Inputs(component);
        if (format is { Channels: true } || model.Absolute != null && component != TensorComponent.VocabularyRows)
            columns = !columns;
        long rows;
        if (component.Banded())
        {
            var projection = ProjectionBands.For(model, component);
            if (projection.WideBands != 0) return;
            rows = checked(projection.Tiles * (columns && dims.Length == 2 ? dims[0] : 1L));
        }
        else if (model.Absolute != null && component == TensorComponent.QueryRows) rows = 3 * dims[0];
        else if (columns) rows = dims.Length == 3 ? checked(dims[0] * dims[1]) : dims[0];
        else if (dims.Length == 3) rows = dims[0] * (component == TensorComponent.FusedExpertRows ? 2 : 1);
        else return;
        if (rows <= TensorSource.SeparateRows) return;
        var key = new Stripes(axis, units, bytes / rows);
        gaps[key] = checked(gaps.GetValueOrDefault(key) + rows - 1);
    }
}
