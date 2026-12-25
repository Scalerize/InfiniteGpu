namespace InfiniteGPU.Compute.Models;

public static partial class GgufDecoder
{
    internal static string Name(string logical, bool recurrent, bool grouped = false, bool normalizedBranches = false)
    {
        if (RotaryWeights.Includes(logical)) return logical;
        if (logical == WeightLayout.Embedding) return "token_embd.weight";
        if (logical == WeightLayout.Output) return "output.weight";
        if (logical == WeightLayout.Normalization) return "output_norm.weight";
        var segment = logical["model.layers.".Length..];
        int end = segment.IndexOf('.');
        if (end < 1) throw GgufHeader.Invalid();
        string key = segment[(end + 1)..];
        string role = key switch
        {
            "input_layernorm.weight" => "attn_norm.weight",
            "post_attention_layernorm.weight" => recurrent || normalizedBranches ? "post_attention_norm.weight" : "ffn_norm.weight",
            "pre_feedforward_layernorm.weight" => "ffn_norm.weight",
            "post_feedforward_layernorm.weight" => "post_ffw_norm.weight",
            "self_attn.q_proj.weight" => "attn_q.weight",
            "self_attn.q_proj.bias" => "attn_q.bias",
            "self_attn.k_proj.weight" => "attn_k.weight",
            "self_attn.k_proj.bias" => "attn_k.bias",
            "self_attn.v_proj.weight" => "attn_v.weight",
            "self_attn.v_proj.bias" => "attn_v.bias",
            "self_attn.o_proj.weight" => "attn_output.weight",
            "self_attn.o_proj.bias" => "attn_output.bias",
            "self_attn.q_norm.weight" => "attn_q_norm.weight",
            "self_attn.k_norm.weight" => "attn_k_norm.weight",
            "mlp.gate_proj.weight" => "ffn_gate.weight",
            "mlp.gate_proj.bias" => "ffn_gate.bias",
            "mlp.up_proj.weight" => "ffn_up.weight",
            "mlp.up_proj.bias" => "ffn_up.bias",
            "mlp.down_proj.weight" => "ffn_down.weight",
            "mlp.down_proj.bias" => "ffn_down.bias",
            "mlp.gate.weight" => "ffn_gate_inp.weight",
            "mlp.experts.gate_proj.weight" => "ffn_gate_exps.weight",
            "mlp.experts.up_proj.weight" => "ffn_up_exps.weight",
            "mlp.experts.gate_up_proj.weight" => "ffn_gate_up_exps.weight",
            "mlp.experts.down_proj.weight" => "ffn_down_exps.weight",
            "mlp.shared_expert_gate.weight" => "ffn_gate_inp_shexp.weight",
            "mlp.shared_expert.gate_proj.weight" => "ffn_gate_shexp.weight",
            "mlp.shared_expert.up_proj.weight" => "ffn_up_shexp.weight",
            "mlp.shared_expert.down_proj.weight" => "ffn_down_shexp.weight",
            "linear_attn.in_proj_qkvz.weight" => grouped ? "ssm_in.weight" : "attn_qkv_gate.weight",
            "linear_attn.in_proj_qkv.weight" => "attn_qkv.weight",
            "linear_attn.in_proj_z.weight" => "attn_gate.weight",
            "linear_attn.in_proj_ba.weight" => grouped ? "ssm_ba.weight" : "ssm_beta_alpha.weight",
            "linear_attn.in_proj_b.weight" => "ssm_beta.weight",
            "linear_attn.in_proj_a.weight" => "ssm_alpha.weight",
            "linear_attn.conv1d.weight" => "ssm_conv1d.weight",
            "linear_attn.decay" => "ssm_a",
            "linear_attn.dt_bias" => "ssm_dt.bias",
            "linear_attn.norm.weight" => "ssm_norm.weight",
            "linear_attn.out_proj.weight" => "ssm_out.weight",
            _ => throw GgufHeader.Invalid()
        };
        return string.Concat("blk.", segment.AsSpan(0, end + 1), role);
    }
}
