using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public static partial class WeightLayout
{
    private static TensorComponent HybridProjection(ReadOnlySpan<char> role, bool bias) => role switch
    {
        "operator_norm" or "post_operator_norm" or "self_attn.q_layernorm" or "self_attn.k_layernorm" or
            "self_attn.q_norm" or "self_attn.k_norm" => TensorComponent.AttentionShared,
        "ffn_norm" or "post_ffn_norm" => TensorComponent.Shared,
        "conv.in_proj" => TensorComponent.HybridInput,
        "conv.conv" => TensorComponent.HybridFilter,
        "conv.out_proj" => bias ? TensorComponent.Leader : TensorComponent.HybridOutput,
        "self_attn.q_proj" => TensorComponent.QueryRows,
        "self_attn.k_proj" or "self_attn.v_proj" => TensorComponent.KeyValueRows,
        "self_attn.gate_proj" => TensorComponent.HeadGate,
        "self_attn.o_proj" or "self_attn.out_proj" => TensorComponent.AttentionInputs,
        "feed_forward.w1" or "feed_forward.w3" => TensorComponent.FeedForwardRows,
        "feed_forward.w2" => TensorComponent.FeedForwardInputs,
        _ => throw TensorSource.Invalid()
    };

    internal static HybridGeometry ResolveHybridOperators(HybridGeometry shape, string prefix, Func<string, bool> has)
    {
        int attention = shape.Operators.IndexOfAny(['s', 'f']);
        bool gated = attention >= 0 && has(prefix + $"layers.{attention}.self_attn.gate_proj.weight");
        for (int i = 0; i < shape.Layers; ++i)
        {
            string root = prefix + $"layers.{i}.";
            bool convolution = shape.Operators[i] == 'c';
            string filter = shape.Axial ? "conv.spatial_conv." : "conv.conv.";
            if (convolution != has(root + filter + "weight") || convolution == has(root + "self_attn.q_proj.weight") ||
                has(root + "self_attn.gate_proj.weight") != (!convolution && gated) ||
                !shape.SandwichNorm && (has(root + "post_operator_norm.weight") || has(root + "post_ffn_norm.weight")) ||
                !shape.ConvolutionBias && (has(root + filter + "bias") || has(root + "conv.in_proj.bias") ||
                    has(root + "conv.out_proj.bias")))
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        return shape with { Gated = gated };
    }

    internal static IEnumerable<TensorShape> HybridBlock(HybridGeometry geometry, string root, int layer)
    {
        int d = geometry.Width, expansion = geometry.Expansion;
        yield return new(root + "operator_norm.weight", [d]);
        yield return new(root + "ffn_norm.weight", [d]);
        if (geometry.SandwichNorm)
        {
            yield return new(root + "post_operator_norm.weight", [d]);
            yield return new(root + "post_ffn_norm.weight", [d]);
        }
        if (geometry.Operators[layer] == 'c')
        {
            string path = root + "conv.";
            string filter = path + (geometry.Axial ? "spatial_conv." : "conv.");
            yield return new(path + "in_proj.weight", [3L * d, d]);
            yield return new(filter + "weight", geometry.Axial
                ? [d, 1, geometry.Kernel, geometry.Kernel] : DepthwiseShape(d, geometry.Kernel, geometry.ChannelsLast));
            yield return new(path + "out_proj.weight", [d, d]);
            if (geometry.ConvolutionBias)
            {
                yield return new(path + "in_proj.bias", [3L * d]);
                yield return new(filter + "bias", [d]);
                yield return new(path + "out_proj.bias", [d]);
            }
        }
        else
        {
            string path = root + "self_attn.";
            string norm = geometry.Gated ? "_norm.weight" : "_layernorm.weight";
            int q = checked(geometry.Heads * geometry.HeadWidth), kv = checked(geometry.KeyValueHeads * geometry.HeadWidth);
            yield return new(path + "q_proj.weight", [q, d]);
            yield return new(path + "k_proj.weight", [kv, d]);
            yield return new(path + "v_proj.weight", [kv, d]);
            yield return new(path + "q" + norm, [geometry.HeadWidth]);
            yield return new(path + "k" + norm, [geometry.HeadWidth]);
            if (geometry.Gated) yield return new(path + "gate_proj.weight", [geometry.Heads, d]);
            yield return new(path + (geometry.Gated ? "o_proj.weight" : "out_proj.weight"), [d, q]);
        }
        yield return new(root + "feed_forward.w1.weight", [expansion, d]);
        yield return new(root + "feed_forward.w3.weight", [expansion, d]);
        yield return new(root + "feed_forward.w2.weight", [d, expansion]);
    }

    /// <summary>Expand one logical matrix into its stored values and any scale tensors.</summary>
    internal static IEnumerable<TensorShape> HybridPhysical(TensorShape logical, ProjectionStorage encoding,
        PackingTable? table = null, int index = 0)
    {
        if (encoding < ProjectionStorage.MxFp8)
        {
            string type = encoding == ProjectionStorage.Float ? "F32" : encoding == ProjectionStorage.Half ? "F16" : "BF16";
            if (table?.At(index, type) is { } packing)
            {
                if (packing.Channels || logical.Dimensions.Length != 2)
                    throw new NotSupportedException(TensorProgram.Incomplete);
                var grouped = packing.Physical(logical);
                yield return grouped;
                foreach (var side in packing.Parameters(grouped)) yield return side;
            }
            else yield return logical with { StorageType = type };
            yield break;
        }
        if (table != null || logical.Dimensions is not [var rows, var columns] || !logical.Name.EndsWith(".weight", StringComparison.Ordinal))
            throw new InvalidDataException(TensorProgram.Incomplete);
        foreach (var t in Projection(logical.Name[..^7], checked((int)rows), checked((int)columns), encoding))
            yield return t;
    }
}
