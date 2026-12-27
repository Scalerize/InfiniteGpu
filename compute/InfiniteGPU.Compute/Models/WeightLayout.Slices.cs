using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

internal enum TensorComponent
{
    Shared, Leader, AttentionShared, QueryRows, KeyValueRows, AttentionInputs, FeedForwardRows, FeedForwardInputs,
    ExpertRows, ExpertInputs, FusedExpertRows, SharedExpertRows, SharedExpertInputs, VocabularyRows, VocabularyShared,
    DeltaJoint, DeltaQkv, DeltaValue, DeltaRates, DeltaRate, DeltaOutput, HybridInput, HybridFilter, HybridOutput,
    RelativeBias, HeadGate, StateInput, StateFilter
}

public static partial class WeightLayout
{
    internal static bool OperatorAxis(this TensorComponent component) =>
        component is >= TensorComponent.DeltaJoint and <= TensorComponent.HybridOutput;

    internal static bool Banded(this TensorComponent component) =>
        component.OperatorAxis() || component is TensorComponent.StateInput or TensorComponent.StateFilter;

    internal static bool HeadAxis(this TensorComponent component) =>
        component is TensorComponent.QueryRows or TensorComponent.AttentionInputs or TensorComponent.RelativeBias or
            TensorComponent.HeadGate || component.OperatorAxis();

    private static IEnumerable<TensorShape> Assigned(IEnumerable<TensorShape> physical, TransformerShape model,
        TensorSlice slice, bool compact)
    {
        foreach (var tensor in physical)
        {
            if (Window(model, slice, tensor.Name, tensor.Dimensions) is not { } window) continue;
            if (!compact || window == default)
            {
                yield return tensor;
                continue;
            }
            var local = tensor with { Dimensions = window.Dimensions(tensor.Dimensions) };
            if (tensor.Packing is { Indexed: true } packing &&
                Inputs(Component(model, tensor.Name)))
            {
                var (_, inputs) = packing.LogicalDimensions(tensor);
                local = local with { Packing = packing with { SourceGroups = checked((int)packing.ChannelGroups(inputs)) } };
            }
            yield return local;
        }
    }

    internal static WeightSlice Assigned(TransformerShape model, TensorSlice slice, WeightSlice tensor) =>
        TryAssign(model, slice, tensor) ??
        throw new InvalidDataException("A provider cannot receive a tensor outside its assignment.");

    internal static WeightSlice? TryAssign(TransformerShape model, TensorSlice slice, WeightSlice tensor) =>
        Window(model, slice, tensor.Name, tensor.Dimensions)?.Select(tensor);

    internal static void ValidateAssigned(TransformerShape model, TensorSlice slice, TensorShape original, WeightSlice tensor)
    {
        var window = Window(model, slice, original.Name, original.Dimensions) ?? throw TensorSource.Invalid();
        var compact = window.Dimensions(original.Dimensions);
        tensor.Validate(original with { Dimensions = compact });
        var (_, stride, rows) = window.Coordinates(original.Dimensions, compact, tensor.DType,
            tensor.SourceLayout?.Kernel == true);
        if ((tensor.SourceLayout?.Stride ?? 0) != stride || (tensor.SourceLayout?.StrideRows ?? 0) != rows)
            throw TensorSource.Invalid();
        var expected = window.Parts(tensor.Offset, original.Dimensions, compact, tensor.DType);
        if (expected != null ? tensor.SourceLayout is not { Split: true, Parts: { } parts } ||
            !expected.AsSpan().SequenceEqual(parts) : tensor.SourceLayout?.Split == true)
            throw TensorSource.Invalid();
    }

    // The local output projections consume only the input channels produced by this
    // rank. Their output bias is added once. Norms are replicated on ranks that
    // execute the corresponding branch. Only the leader performs token lookup.
    internal static TensorComponent Component(TransformerShape model, string name, GroupedPacking? format = null)
    {
        var component = Projection(model, name, format != null || model.Gated != null || model.Hybrid != null);
        if (component is TensorComponent.Shared or TensorComponent.AttentionShared or TensorComponent.Leader)
            return component;
        var field = name.AsSpan(name.LastIndexOf('.') + 1);
        if (field is "weight" or "qweight" or "bias") return component;
        bool inputs = Inputs(component);
        int width = ChannelWidth(model, component);
        var replica = component switch
        {
            TensorComponent.VocabularyRows => TensorComponent.VocabularyShared,
            TensorComponent.KeyValueRows => TensorComponent.AttentionShared,
            _ when component.HeadAxis() => TensorComponent.AttentionShared,
            _ => TensorComponent.Shared
        };
        if ((model.Gated != null || model.Hybrid != null) && field is "input_scale" or "weight_scale_2") return replica;
        if (format is not { } packing) return component;
        if (packing.Channels)
        {
            if (field is "g_idx") return inputs ? component : replica;
            if (inputs && (packing.Indexed || packing.GroupSize >= width)) return replica;
        }
        if (packing.Scales is { } scales &&
            (field is "input_scale" or "activation_scale" || scales.Layout != ScaleLayout.Grid ||
                (inputs ? packing.GroupSize : scales.Rows) >= width))
            return replica;
        return component;
    }

    private static TensorComponent Projection(TransformerShape model, string name, bool packed)
    {
        var root = model.Gated != null ? GatedDecoderGeometry.Language + "layers." :
            model.Hybrid is { } hybrid ? hybrid.Prefix + "layers." : model.LayerPrefix;
        if (!name.StartsWith(root, StringComparison.Ordinal))
        {
            // Loop gates and the final residual mixer are outside the layer
            // tree and belong to the leader along with the final norm.
            // Code generation replaces the language projection. Its depth
            // decoder, codebook and token lookups stay on the input provider.
            if (model.Hybrid?.Feedback != null) return TensorComponent.Leader;
            string head = model.Tied ? Tokens(model) : model.Hybrid?.Head ?? model.HeadName;
            if (name == head || packed && head.EndsWith(".weight", StringComparison.Ordinal) &&
                name.AsSpan().StartsWith(head.AsSpan()[..^6], StringComparison.Ordinal))
                return TensorComponent.VocabularyRows;
            return RotaryWeights.Includes(name) ? TensorComponent.AttentionShared : TensorComponent.Leader;
        }
        var path = name.AsSpan(root.Length);
        path = path[(path.IndexOf('.') + 1)..];
        int dot = path.LastIndexOf('.');
        if (dot < 0) return TensorComponent.Shared;
        var field = path[(dot + 1)..];
        if (model.CrossAttention != null) return ConditionalProjection(path[..dot], field is "bias");
        if (model.StateSpace != null) return SelectiveProjection(path[..dot], field);
        if (model.Hybrid != null) return HybridProjection(path[..dot], field is "bias");
        if (path.StartsWith("self_attn.indexer.", StringComparison.Ordinal)) return TensorComponent.Leader;
        if (model.Delta?.Streams != null &&
            (path.StartsWith("attn_hyper_connection.", StringComparison.Ordinal) ||
             path.StartsWith("mlp_hyper_connection.", StringComparison.Ordinal) ||
             path.StartsWith("ple.", StringComparison.Ordinal))) return TensorComponent.Leader;
        return path[..dot] switch
        {
            "input_layernorm" or "ln_1" or "self_attn.q_norm" or "self_attn.k_norm" => TensorComponent.AttentionShared,
            "post_attention_layernorm" when model.Residuals != null || model.Gated != null => TensorComponent.AttentionShared,
            "self_attn.q_a_proj" or "self_attn.q_a_layernorm" or
                "self_attn.kv_a_proj_with_mqa" or "self_attn.kv_a_layernorm" => TensorComponent.AttentionShared,
            "self_attn.q_proj" or "self_attn.q_b_proj" or "self_attn.gate_proj" or "attn.c_attn" => TensorComponent.QueryRows,
            "self_attn.k_proj" or "self_attn.v_proj" or "self_attn.kv_b_proj" => TensorComponent.KeyValueRows,
            "mlp.gate_proj" or "mlp.up_proj" or "mlp.c_fc" => TensorComponent.FeedForwardRows,
            "self_attn.o_proj" or "attn.c_proj" => field is "bias" ? TensorComponent.Leader : TensorComponent.AttentionInputs,
            "mlp.down_proj" or "mlp.c_proj" => field is "bias" ? TensorComponent.Leader : TensorComponent.FeedForwardInputs,
            "linear_attn.in_proj_qkvz" => TensorComponent.DeltaJoint,
            "linear_attn.in_proj_qkv" or "linear_attn.conv1d" => TensorComponent.DeltaQkv,
            "linear_attn.in_proj_z" => TensorComponent.DeltaValue,
            "linear_attn.in_proj_ba" => TensorComponent.DeltaRates,
            "linear_attn.in_proj_b" or "linear_attn.in_proj_a" => TensorComponent.DeltaRate,
            "linear_attn" when field is "A_log" or "decay" or "dt_bias" => TensorComponent.DeltaRate,
            "linear_attn.norm" => TensorComponent.AttentionShared,
            "linear_attn.out_proj" => TensorComponent.DeltaOutput,
            _ => model.Experts == null ? TensorComponent.Shared : ExpertComponent(path)
        };
    }

    private static TensorComponent ExpertComponent(ReadOnlySpan<char> path)
    {
        int root = path.IndexOf('.');
        if (root < 0 || path[..root] is not ("mlp" or "block_sparse_moe")) return TensorComponent.Shared;
        var branch = path[(root + 1)..];
        if (branch.StartsWith("gate.", StringComparison.Ordinal)) return TensorComponent.Leader;
        bool shared = branch.StartsWith("shared_expert.", StringComparison.Ordinal) ||
            branch.StartsWith("shared_experts.", StringComparison.Ordinal);
        if (!shared && !branch.StartsWith("experts.", StringComparison.Ordinal)) return TensorComponent.Shared;
        branch = branch[(branch.IndexOf('.') + 1)..];
        if (!branch.IsEmpty && char.IsAsciiDigit(branch[0])) branch = branch[(branch.IndexOf('.') + 1)..];
        int end = branch.IndexOf('.');
        var module = end < 0 ? branch : branch[..end];
        return module switch
        {
            "gate_proj" or "up_proj" or "w1" or "w3" => shared ? TensorComponent.SharedExpertRows : TensorComponent.ExpertRows,
            "down_proj" or "w2" => shared ? TensorComponent.SharedExpertInputs : TensorComponent.ExpertInputs,
            "gate_up_proj" => TensorComponent.FusedExpertRows,
            _ => TensorComponent.Shared
        };
    }

    internal static bool Inputs(TensorComponent component) => component is TensorComponent.AttentionInputs or
        TensorComponent.FeedForwardInputs or TensorComponent.ExpertInputs or TensorComponent.SharedExpertInputs or
        TensorComponent.DeltaOutput or TensorComponent.HybridOutput or TensorComponent.RelativeBias;

    // MLA shares the low-rank projection across heads. Its expansion stores
    // content and values together, while the output only consumes values.
    internal static int ChannelsPerHead(TransformerShape model, TensorComponent component) => component switch
    {
        TensorComponent.QueryRows when model.Delta != null => checked(model.HeadWidth * 2),
        TensorComponent.RelativeBias or TensorComponent.HeadGate => 1,
        TensorComponent.KeyValueRows when model.Latent is { } latent => checked(latent.Content + latent.Value),
        TensorComponent.AttentionInputs when model.Latent is { } latent => latent.Value,
        _ => model.HeadWidth
    };

    internal static int ChannelWidth(TransformerShape model, TensorComponent component) => component switch
    {
        TensorComponent.QueryRows or TensorComponent.AttentionInputs or TensorComponent.RelativeBias or TensorComponent.HeadGate =>
            checked(model.Heads * ChannelsPerHead(model, component)),
        TensorComponent.KeyValueRows => checked(model.KeyValueHeads * ChannelsPerHead(model, component)),
        TensorComponent.VocabularyRows => model.Vocabulary,
        TensorComponent.ExpertRows or TensorComponent.ExpertInputs or TensorComponent.FusedExpertRows => model.Experts!.Channels,
        TensorComponent.SharedExpertRows or TensorComponent.SharedExpertInputs => model.Experts!.SharedChannels,
        _ when component.Banded() => ProjectionBands.For(model, component).Width,
        _ => model.Expansion
    };

    private static TensorWindow? Window(TransformerShape model, TensorSlice slice, string name, long[] dimensions)
    {
        var format = model.Storage?.PackingFor(model, name) ?? model.Hybrid?.Layout.PackingFor(name);
        var component = Component(model, name, format);
        if (component == TensorComponent.Leader && slice.Index != 0) return null;
        if (slice.Heads == 0 && (component.HeadAxis() || component is TensorComponent.KeyValueRows or
            TensorComponent.AttentionShared)) return null;
        if (component is TensorComponent.VocabularyRows or TensorComponent.VocabularyShared)
        {
            if (slice.TokenCount == 0) return slice.Index == 0 ? new TensorWindow() : null;
            if (component == TensorComponent.VocabularyShared || model.Tied && slice.Index == 0) return new TensorWindow();
        }
        if (component is TensorComponent.Leader or TensorComponent.Shared or TensorComponent.AttentionShared)
            return new TensorWindow();
        if (component.Banded())
        {
            var projection = ProjectionBands.For(model, component);
            bool transposed = dimensions.Length == 2 && Inputs(component) != (format is { Channels: true });
            return component.OperatorAxis()
                ? projection.Window(dimensions, model.Heads, slice.FirstHead, slice.Heads, transposed)
                : projection.Window(dimensions, model.Expansion, slice.FirstNeuron, slice.Neurons, transposed);
        }
        int width = ChannelWidth(model, component);
        int headWidth = ChannelsPerHead(model, component);
        int first, count;
        checked
        {
            (first, count) = component switch
            {
                TensorComponent.QueryRows or TensorComponent.AttentionInputs or TensorComponent.RelativeBias or TensorComponent.HeadGate =>
                    (slice.FirstHead * headWidth, slice.Heads * headWidth),
                TensorComponent.KeyValueRows =>
                    (slice.FirstKeyValueHead * headWidth, slice.KeyValueHeads * headWidth),
                TensorComponent.VocabularyRows => (slice.FirstToken, slice.TokenCount),
                _ => ((int)((long)slice.FirstNeuron * width / model.Expansion),
                    (int)((long)slice.Neurons * width / model.Expansion))
            };
        }
        if (model.Absolute != null && component == TensorComponent.QueryRows)
            return new(0, 0, first, count, ColumnPlanes: 3);
        bool inputFirst = dimensions.Length == 2 && (format is { Channels: true } ||
            model.Absolute != null && component != TensorComponent.VocabularyRows);
        var axis = Inputs(component) ? ProjectionAxis.Contracted : ProjectionAxis.Columns;
        var placement = ProjectionPartition.Linear(axis, transposeWeight: !inputFirst);
        return placement.WeightAxis == 1 && dimensions.Length >= 2 ? TensorWindow.Inputs(dimensions, width, first, count)
            : TensorWindow.Outputs(dimensions, width, first, count, component == TensorComponent.FusedExpertRows ? 2 : 1);
    }
}
