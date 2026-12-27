using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

[Flags]
internal enum EncoderMatrix
{
    None = 0, Query = 1, Key = 2, Value = 4, Output = 8, Expand = 16, Contract = 32,
    Packed = Query | Key | Value, Complete = Packed | Output | Expand | Contract
}

internal enum EncoderAxis { Both, Fixed, Rows, Columns, Final, Joined, GateAndUp, HeadGate, PositionIndex, Message }

/// <summary>One mapping shared by admission and provider staging. The output
/// projection reduces the channels of its own branch and adds its bias once.</summary>
internal readonly record struct EncoderProjection(bool Attention, EncoderAxis Mode, EncoderMatrix Projection = default,
    GroupedPacking? Format = null, bool Auxiliary = false, bool Cross = false)
{
    internal bool Variable => Mode is EncoderAxis.Rows or EncoderAxis.Columns or EncoderAxis.Joined or
        EncoderAxis.HeadGate or EncoderAxis.GateAndUp;

    internal static EncoderProjection For(WeightSlice tensor, GroupedRows? packed, bool paired)
    {
        string key = packed?.WeightOf(tensor.Name) ?? tensor.Name;
        var role = Named(key, paired);
        if (packed == null || key == tensor.Name && !BlockMatrixIndex.NeedsConfiguration(tensor)) return role;
        var format = packed.Format(key);
        if (key == tensor.Name) return role with { Format = format };

        // All side tensors have already been validated against the original
        // projection. Global scales and single-group axes are replicated.
        var mode = role.Mode;
        if (mode == EncoderAxis.Message || tensor.Dimensions.Length < 2 ||
            tensor.Dimensions[mode == EncoderAxis.Rows ? 0 : 1] == 1)
            mode = EncoderAxis.Fixed;
        return new(role.Attention, mode, Format: format, Auxiliary: true, Cross: role.Cross);
    }

    private static EncoderProjection Named(ReadOnlySpan<char> name, bool paired)
    {
        // Each reduction reads its own pre-norm. The encoder's final norm
        // belongs only to the last FFN interval, after the residual is merged.
        if (name.StartsWith(DenoisingStack.Stack, StringComparison.Ordinal))
        {
            if (name.EndsWith(".layer.0.layer_norm.weight", StringComparison.Ordinal)) return new(true, EncoderAxis.Fixed);
            if (name.EndsWith(".layer.1.layer_norm.weight", StringComparison.Ordinal)) return new(false, EncoderAxis.Fixed);
        }
        if (name.SequenceEqual(DenoisingStack.Text + "encoder.final_layer_norm.weight")) return new(false, EncoderAxis.Final);
        // XCLIP mixes the frames before splitting image attention. Each rank
        // needs that complete operation, including the message output bias.
        if (name.Contains(".message_attn.", StringComparison.Ordinal) ||
            name.Contains(".message_fc.", StringComparison.Ordinal) ||
            name.Contains(".message_ln.", StringComparison.Ordinal))
            return new(true, EncoderAxis.Message);
        if (!paired) return Named(name);
        // Divided TimeSformer attention first updates each patch across time.
        // Its second dense layer consumes the reduced temporal update once.
        if (name.Contains(".temporal_dense.", StringComparison.Ordinal))
            return new(true, EncoderAxis.Final);
        if (name.Contains(".temporal_layernorm.", StringComparison.Ordinal))
            return new(true, EncoderAxis.Fixed);
        if (name.Contains(".layernorm_before.", StringComparison.Ordinal))
            return new(true, EncoderAxis.Fixed, Cross: true);
        if (name.Contains(".layernorm_after.", StringComparison.Ordinal))
            return new(false, EncoderAxis.Fixed);
        if (name.Contains(".self_attn_layer_norm.", StringComparison.Ordinal) ||
            name.Contains(".layer.0.layer_norm.", StringComparison.Ordinal))
            return new(true, EncoderAxis.Fixed);
        if (name.Contains(".encoder_attn_layer_norm.", StringComparison.Ordinal) ||
            name.Contains(".layer.1.layer_norm.", StringComparison.Ordinal))
            return new(true, EncoderAxis.Fixed, Cross: true);
        if (name.Contains(".final_layer_norm.", StringComparison.Ordinal) ||
            name.Contains(".layer.2.layer_norm.", StringComparison.Ordinal))
            return new(false, EncoderAxis.Fixed);
        var role = Named(name);
        return name.Contains(".attention.attention.", StringComparison.Ordinal) ||
            name.Contains(".attention.output.", StringComparison.Ordinal) ||
            name.Contains(".encoder_attn.", StringComparison.Ordinal) ||
            name.Contains(".EncDecAttention.", StringComparison.Ordinal) ? role with { Cross = true } : role;
    }

    private static EncoderProjection Named(ReadOnlySpan<char> name)
    {
        bool bias = name.EndsWith(".bias", StringComparison.Ordinal);
        if (name.EndsWith(".q_bias", StringComparison.Ordinal) || name.EndsWith(".v_bias", StringComparison.Ordinal))
            return new(true, EncoderAxis.Rows);
        if (!bias && !name.EndsWith(".weight", StringComparison.Ordinal))
        {
            if (name.EndsWith(".relative_position_bias.relative_position_bias_table", StringComparison.Ordinal))
                return new(true, EncoderAxis.Columns);
            if (name.EndsWith(".relative_position_bias.relative_position_index", StringComparison.Ordinal))
                return new(true, EncoderAxis.PositionIndex);
            if (name.EndsWith(".attention.gru_rel_pos_const", StringComparison.Ordinal))
                return new(true, EncoderAxis.HeadGate);
            if (name.EndsWith(".lambda_1", StringComparison.Ordinal) || name.EndsWith(".layer_scale1.lambda1", StringComparison.Ordinal))
                return new(true, EncoderAxis.Fixed);
            if (name.EndsWith(".lambda_2", StringComparison.Ordinal) || name.EndsWith(".layer_scale2.lambda1", StringComparison.Ordinal))
                return new(false, EncoderAxis.Fixed);
            return default;
        }
        var path = name[..name.LastIndexOf('.')];
        var part = path[(path.LastIndexOf('.') + 1)..];
        var output = bias ? EncoderAxis.Final : EncoderAxis.Columns;
        return part switch
        {
            "query" or "q" or "q_proj" or "q_lin" => new(true, EncoderAxis.Rows, EncoderMatrix.Query),
            "key" or "k" or "k_proj" or "k_lin" => new(true, EncoderAxis.Rows, EncoderMatrix.Key),
            "value" or "v" or "v_proj" or "v_lin" => new(true, EncoderAxis.Rows, EncoderMatrix.Value),
            "qkv" when path.EndsWith(".attention.attention.qkv", StringComparison.Ordinal) ||
                path.EndsWith(".temporal_attention.attention.qkv", StringComparison.Ordinal) ||
                path.EndsWith(".self_attn.qkv", StringComparison.Ordinal)
                => new(true, EncoderAxis.Joined, EncoderMatrix.Packed),
            "relative_attention_bias" or "rel_attn_embed" => new(true, EncoderAxis.Columns),
            "distance_embedding" or "gru_rel_pos_linear" => new(true, EncoderAxis.Fixed),
            "o" or "out_proj" or "o_proj" or "out_lin" => new(true, output, EncoderMatrix.Output),
            "projection" when path.EndsWith(".self_attn.projection", StringComparison.Ordinal)
                => new(true, output, EncoderMatrix.Output),
            "dense" when path.EndsWith(".attention.output.dense", StringComparison.Ordinal) ||
                path.EndsWith(".temporal_attention.output.dense", StringComparison.Ordinal)
                => new(true, output, EncoderMatrix.Output),
            "dense" when path.EndsWith(".intermediate.dense", StringComparison.Ordinal)
                => new(false, EncoderAxis.Rows, EncoderMatrix.Expand),
            "dense" when path.EndsWith(".output.dense", StringComparison.Ordinal)
                => new(false, output, EncoderMatrix.Contract),
            "weights_in" => new(false, EncoderAxis.GateAndUp, EncoderMatrix.Expand),
            "lin1" or "fc1" or "wi" or "wi_0" or "wi_1" or "intermediate_dense" or "up_proj" or "gate_proj"
                => new(false, EncoderAxis.Rows, EncoderMatrix.Expand),
            "lin2" or "fc2" or "wo" or "output_dense" or "down_proj" or "weights_out"
                => new(false, output, EncoderMatrix.Contract),
            _ => default
        };
    }

    internal int Columns(WeightSlice tensor)
    {
        if (tensor.Ggml is { } type) return GgmlRows.Columns(tensor, type);
        long columns = tensor.Dimensions[1];
        if (!Auxiliary && Format is { Scaled: false } format)
            columns = checked(columns * 32) / format.Bits;
        return checked((int)columns);
    }

    internal int Step(WeightSlice tensor, int units)
    {
        if (units <= 0 || tensor.Length <= 0) return 0;
        if (Auxiliary && Mode == EncoderAxis.Fixed) return 1;
        if (Mode == EncoderAxis.PositionIndex)
            return Format == null && tensor.Ggml == null && tensor.DType is "I32" or "I64" &&
                tensor.Dimensions is [> 0] or [> 0, > 0] ? 1 : 0;
        if (Mode == EncoderAxis.HeadGate)
            return Format == null && tensor.Ggml == null && tensor.DType is "F32" or "BF16" or "F16" &&
                tensor.SourceLayout?.Kernel != true && tensor.Dimensions is [1, var heads, 1, 1] && heads == units ? 1 : 0;
        if (tensor.Dimensions is not ([> 0 and <= int.MaxValue] or
                [> 0 and <= int.MaxValue, > 0 and <= int.MaxValue])) return 0;
        var dims = tensor.Dimensions;
        if (Auxiliary)
            return Mode is EncoderAxis.Rows or EncoderAxis.Columns && dims.Length == 2
                ? units / TensorAlignment.Gcd(units, (int)dims[Mode == EncoderAxis.Rows ? 0 : 1]) : 0;
        if (Mode == EncoderAxis.Message && (tensor.Ggml != null || Format != null))
            return dims.Length == 2 ? 1 : 0;
        if (tensor.Ggml != null)
        {
            if (Projection == EncoderMatrix.None || !Variable || tensor.Dimensions.Length != 2) return 0;
        }
        else if (Format != null)
        {
            if (Projection == EncoderMatrix.None || Mode is not (EncoderAxis.Rows or EncoderAxis.Columns) ||
                dims.Length != 2) return 0;
        }
        else if (tensor.DType is not ("F32" or "BF16" or "F16")) return 0;
        bool valid = Mode switch
        {
            EncoderAxis.Rows => dims[0] % units == 0,
            EncoderAxis.Joined => dims[0] % (3L * units) == 0,
            EncoderAxis.GateAndUp => dims[0] == 2L * units && tensor.SourceLayout?.Kernel != true,
            EncoderAxis.Columns => dims.Length == 2 && Columns(tensor) % units == 0,
            EncoderAxis.Fixed or EncoderAxis.Message => true,
            EncoderAxis.Final when Projection == EncoderMatrix.None => true,
            _ => dims.Length == 1
        };
        if (!valid) return 0;
        if (Format is { } format)
        {
            // An affine input cut must keep integral code words as well as
            // complete scale groups. A ragged or token-wide group stays whole.
            if (format.Scales is not { } scales)
                return Mode == EncoderAxis.Columns ? units / TensorAlignment.Gcd(units, (int)dims[1]) : 1;
            bool input = Mode == EncoderAxis.Columns;
            int width = input ? Columns(tensor) : (int)dims[0];
            int step = 1;
            if (scales.Layout == ScaleLayout.Grid)
            {
                int group = input ? format.GroupSize : scales.Rows;
                if (group < width) step = GroupStep(group);
            }
            if (input && scales.Input is { ScaleType: null } dynamicScale)
                step = TensorAlignment.Lcm(step, GroupStep(dynamicScale.GroupSize));
            return step;

            int GroupStep(int size) => size <= 0 || width % size != 0 ? units :
                units / TensorAlignment.Gcd(units, width / size);
        }
        if (Mode != EncoderAxis.Columns || tensor.Ggml is not { } type) return 1;
        int blocks = Columns(tensor) / GgmlBlock.For(type).Elements;
        return units / TensorAlignment.Gcd(units, blocks);
    }

    internal static WeightSlice[] Select(WeightSlice[] weights, TensorSection section, GroupedRows? packed, bool paired)
    {
        bool cross = section.Second(paired);
        section = section.Operator(paired);
        packed?.Bind(weights);
        var result = new List<WeightSlice>(weights.Length);
        foreach (var tensor in weights)
        {
            var role = For(tensor, packed, paired);
            if (role.Mode != EncoderAxis.Both && (role.Attention != section.Attention || role.Cross != cross) ||
                role.Mode == EncoderAxis.Final && !section.Ends) continue;
            int step = role.Step(tensor, section.Total);
            if (step < 1 || section.First % step != 0 || section.Count % step != 0)
                throw TensorSource.Invalid();
            switch (role.Mode)
            {
                case EncoderAxis.Rows:
                    result.Add(TensorWindow.Outputs(tensor.Dimensions, section.Total, section.First, section.Count).Select(tensor));
                    break;
                case EncoderAxis.Columns:
                    result.Add(TensorWindow.Inputs(tensor.Dimensions, section.Total, section.First, section.Count).Select(tensor));
                    break;
                case EncoderAxis.HeadGate:
                    // WavLM stores one contiguous scalar per head, with three
                    // singleton axes for broadcasting over batches and time.
                    var vector = tensor with { Dimensions = [section.Total] };
                    var gate = new TensorWindow(section.First, section.Count).Select(vector);
                    result.Add(gate with { Dimensions = [1, section.Count, 1, 1] });
                    break;
                case EncoderAxis.Joined when tensor.Name.Contains(".self_attn.qkv.", StringComparison.Ordinal):
                case EncoderAxis.GateAndUp:
                    var bands = new ProjectionBands((int)tensor.Dimensions[0], role.Mode == EncoderAxis.Joined ? 3 : 2);
                    result.Add(bands.Window(tensor.Dimensions, section.Total, section.First, section.Count, false).Select(tensor));
                    break;
                case EncoderAxis.Joined:
                    // Legacy vision checkpoints join Q,K,V. The runtime can use
                    // the three ordinary names, so keep three disjoint row ranges.
                    int width = checked((int)(tensor.Dimensions[0] / 3));
                    int head = width / section.Total;
                    int start = section.First * head;
                    int field = tensor.Name.LastIndexOf('.');
                    foreach (string key in new[] { "query", "key", "value" })
                    {
                        var selected = new TensorWindow(start, section.Count * head).Select(tensor);
                        result.Add(selected with { Name = tensor.Name[..(field - 3)] + key + tensor.Name[field..] });
                        start += width;
                    }
                    break;
                default:
                    result.Add(tensor);
                    break;
            }
        }
        return result.ToArray();
    }
}
