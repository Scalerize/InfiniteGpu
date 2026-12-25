using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Logical matrices keep the same names and dimensions with dense, packed or streamed base weights.</summary>
public readonly record struct AdapterTarget(string Name, int Input, int Output)
{
    public string CheckpointPrefix => "base_model.model." + Name + ".";
}

public static class AdapterLayout
{
    public static (AdapterTarget First, AdapterTarget Second) Layer(TransformerShape shape, int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)shape.Layers);
        int width = shape.Width;
        var delta = shape.Delta;
        var hybrid = shape.Hybrid;
        string prefix = hybrid?.Prefix ?? (shape.Gated != null ? GatedDecoderGeometry.Language : shape.LayerRoot);
        string root = FormattableString.Invariant($"{prefix}layers.{index}.");
        if (shape.StateSpace != null)
            return (new(root + "mixer.in_proj", width, checked(2 * shape.Expansion)),
                new(root + "mixer.out_proj", shape.Expansion, width));
        if (hybrid?.Geometry.Operators[index] == 'c')
            return (new(root + "conv.in_proj", width, checked(3 * width)), new(root + "conv.out_proj", width, width));
        if (delta != null && delta.Recurrent(index))
        {
            string name = delta.JointProjection ? "in_proj_qkvz" : "in_proj_qkv";
            int output = checked(delta.ConvWidth + (delta.JointProjection ? delta.ValueWidth : 0));
            return (new(root + "linear_attn." + name, width, output),
                new(root + "linear_attn.out_proj", delta.ValueWidth, width));
        }
        // Keep the historical names for the logical slices of a packed affine qkv matrix.
        string attention = shape.Absolute is { } layout ? layout.Layer(index) + "attn." : root + "self_attn.";
        int query = shape.ProjectedQueryWidth;
        return (new(attention + "q_proj", width, query), new(attention + "v_proj", width, shape.KeyValueWidth));
    }

    /// <summary>Count both factors without allocating per-layer strings while searching placements.</summary>
    internal static long Elements(TransformerShape shape, LayerRange layers, int rank)
    {
        if (rank == 0) return 0;
        checked
        {
            long width = shape.Width;
            if (shape.StateSpace != null) return rank * (2L * width + 3L * shape.Expansion) * layers.Count;
            long attention = 2L * width + shape.QueryWidth + shape.KeyValueWidth;
            if (shape.Delta is { } delta)
            {
                int recurrent = delta.Pattern.AsSpan(layers.Start, layers.Count).Count('r');
                long linear = 2L * width + delta.ConvWidth + (delta.JointProjection ? 2L : 1L) * delta.ValueWidth;
                return rank * ((layers.Count - recurrent) * (attention + shape.QueryWidth) + recurrent * linear);
            }
            int convolution = shape.Hybrid is { } hybrid
                ? hybrid.Geometry.Operators.AsSpan(layers.Start, layers.Count).Count('c') : 0;
            return rank * ((layers.Count - convolution) * attention + convolution * 6L * width);
        }
    }

    // Both low-rank inner products need their hidden rows for backward. The ordinary decoder
    // budget already includes q/k/v, residuals and the feed-forward intermediates.
    internal static long RetainedBytes(TransformerShape shape, LayerRange layers, int rank, long tokens,
        int groupSize = int.MaxValue)
    {
        checked
        {
            int count = Math.Min(layers.Count, groupSize);
            long elements = 2L * rank * tokens * count;
            if (shape.Gated != null)
                elements += tokens * (4L * shape.Width + 2L * shape.QueryWidth) * count;
            if (shape.Hybrid is { } hybrid)
            {
                var geometry = hybrid.Geometry;
                int convolution = geometry.Operators.AsSpan(layers.Start, layers.Count).Count('c');
                int attention = Math.Min(layers.Count - convolution, groupSize);
                convolution = Math.Min(convolution, groupSize);
                if (geometry.SandwichNorm) elements += tokens * 2L * shape.Width * count;
                if (geometry.Gated) elements += tokens * shape.QueryWidth * attention;
                // Causal filters are padded independently at each packed sequence boundary.
                long padding = Math.Min(tokens, DecoderRequest.MaxPackedSequences) * (geometry.Kernel - 1L);
                elements += (tokens * 5L + padding) * shape.Width * convolution;
            }
            return elements * sizeof(float);
        }
    }
}
