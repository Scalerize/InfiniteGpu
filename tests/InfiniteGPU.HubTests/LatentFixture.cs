using System.Text.Json;
using System.Text.Json.Nodes;

namespace InfiniteGPU.HubTests;

/// <summary>A tiny mixed FP8 decoder with a shared index across the loop exit.
/// The dimensions and keys here are independent of WeightLayout.</summary>
internal static class LatentFixture
{
    internal const string Root = "model.language_model.";
    internal static JsonObject Description() => JsonNode.Parse("""
        {
          "model_type":"unknown_container",
          "text_config":{
            "model_type":"unknown_decoder","num_hidden_layers":5,"vocab_size":24,"hidden_size":8,
            "intermediate_size":16,"num_attention_heads":2,"num_key_value_heads":2,
            "q_lora_rank":6,"kv_lora_rank":4,"qk_nope_head_dim":2,"qk_rope_head_dim":6,"v_head_dim":6,
            "rms_norm_eps":0.00001,"rope_interleave":true,"max_position_embeddings":32,
            "rope_parameters":{"rope_theta":1000,"mrope_section":[1,1,1]},
            "index_n_heads":2,"index_head_dim":8,"index_topk":3,"indexer_rope_interleave":true,
            "layer_types":["indexed_attention","indexed_attention","indexed_attention","indexed_attention","indexed_attention"],
            "indexer_types":["full","full","shared","full","shared"],
            "loop_prelude_layers":1,"loop_layers":3,"loop_cycles":2,"loop_coda_layers":1,"loop_swa_window":2,
            "first_k_dense_replace":1,"mlp_layer_types":["dense","sparse","sparse","sparse","sparse"],
            "n_routed_experts":4,"n_shared_experts":1,"num_experts_per_tok":2,"moe_intermediate_size":8,
            "scoring_func":"sigmoid","topk_method":"noaux_tc","moe_router_dtype":"float32",
            "norm_topk_prob":true,"routed_scaling_factor":2.5,"n_group":1,"topk_group":1,
            "num_nextn_predict_layers":1,"eos_token_id":[22,23]
          },
          "quantization_config":{"quant_method":"fp8","fmt":"e4m3","activation_scheme":"dynamic","weight_block_size":[4,4]}
        }
        """)!.AsObject();

    internal static void Write(string directory, bool packed = true, bool vision = false)
    {
        var config = Description();
        if (!packed) config.Remove("quantization_config");
        if (vision)
        {
            config["text_config"]!["max_position_embeddings"] = 1024;
            config["image_token_id"] = 16;
            config["video_token_id"] = 17;
            config["image_start_token_id"] = 18;
            config["image_end_token_id"] = 19;
            config["video_start_token_id"] = 20;
            config["video_end_token_id"] = 21;
            config["vision_config"] = JsonNode.Parse("""
                {"depth":2,"hidden_size":8,"num_heads":2,"intermediate_size":16,
                 "in_channels":3,"temporal_patch_size":2,"patch_size":2,"spatial_merge_size":2,
                 "out_hidden_size":8,"attention_bias":true,"hidden_act":"silu","rms_norm_eps":0.00001}
                """);
        }
        File.WriteAllText(Path.Combine(directory, "config.json"), config.ToJsonString());
        var header = new JsonObject();
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        Add(Root + "embed_tokens.weight", [24, 8]);
        Add(Root + "norm.weight", [8]);
        Add("lm_head.weight", [24, 8]);
        for (int i = 0; i < 2; ++i)
        {
            Add($"loop_region_gate_1_{i}.weight", [1, 8]);
            Add($"loop_region_gate_1_{i}.bias", [1]);
        }
        for (int i = 0; i < 5; i++)
        {
            string layer = Root + $"layers.{i}.", key = layer + "self_attn.";
            Add(layer + "input_layernorm.weight", [8]);
            Add(layer + "post_attention_layernorm.weight", [8]);
            Add(key + "q_a_proj.weight", [6, 8], packed);
            Add(key + "q_a_layernorm.weight", [6]);
            Add(key + "q_b_proj.weight", [16, 6], packed);
            Add(key + "kv_a_proj_with_mqa.weight", [10, 8], packed);
            Add(key + "kv_a_layernorm.weight", [4]);
            Add(key + "kv_b_proj.weight", [16, 4], packed);
            Add(key + "o_proj.weight", [8, 12], packed);
            if (i is 0 or 1 or 3)
            {
                Add(key + "indexer.wq_b.weight", [16, 6], packed);
                Add(key + "indexer.wk.weight", [8, 8], packed);
                Add(key + "indexer.k_norm.weight", [8]);
                Add(key + "indexer.k_norm.bias", [8]);
                Add(key + "indexer.weights_proj.weight", [2, 8]);
            }
            if (i == 0) Mlp(layer + "mlp.", 16);
            else
            {
                Add(layer + "mlp.gate.weight", [4, 8]);
                Add(layer + "mlp.gate.e_score_correction_bias", [4]);
                Mlp(layer + "mlp.shared_experts.", 8);
                for (int j = 0; j < 4; j++) Mlp(layer + $"mlp.experts.{j}.", 8);
            }
        }
        Add(Root + "layers.5.mlp.experts.0.gate_proj.weight", [8, 8], packed);
        if (vision)
        {
            const string tower = "model.visual.";
            Add(tower + "renamed_stem.weight", [8, 3, 2, 2, 2]);
            Add(tower + "renamed_stem.bias", [8]);
            for (int i = 0; i < 2; i++)
            {
                string block = tower + $"blocks.{i}.";
                Add(block + "norm1.weight", [8]);
                Add(block + "norm2.weight", [8]);
                Add(block + "attn.q_norm.weight", [4]);
                Add(block + "attn.k_norm.weight", [4]);
                Linear(block + "attn.qkv", 24, 8);
                Linear(block + "attn.proj", 8, 8);
                Linear(block + "mlp.gate_proj", 16, 8);
                Linear(block + "mlp.up_proj", 16, 8);
                Linear(block + "mlp.down_proj", 8, 16);
            }
            Add(tower + "post_layernorm.weight", [8]);
            Add(tower + "reduce.weight", [8, 8, 2, 2]);
            Add(tower + "reduce.bias", [8]);
            Add(tower + "merger.proj.weight", [8, 8]);
            Add(tower + "merger.post_projection_norm.weight", [8]);
            Add(tower + "merger.post_projection_norm.bias", [8]);
            Add(tower + "merger.gate_proj.weight", [16, 8]);
            Add(tower + "merger.up_proj.weight", [16, 8]);
            Add(tower + "merger.down_proj.weight", [8, 16]);
        }
        using var file = new BinaryWriter(File.Create(Path.Combine(directory, "model.safetensors")));
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(header);
        file.Write((long)json.Length);
        file.Write(json);
        file.Write(data.ToArray());

        void Linear(string prefix, int output, int input)
        {
            Add(prefix + ".weight", [output, input]);
            Add(prefix + ".bias", [output]);
        }

        void Mlp(string prefix, int size)
        {
            Add(prefix + "gate_proj.weight", [size, 8], packed);
            Add(prefix + "up_proj.weight", [size, 8], packed);
            Add(prefix + "down_proj.weight", [8, size], packed);
        }

        void Add(string name, int[] shape, bool fp8 = false)
        {
            uint state = 17;
            foreach (char c in name) state = unchecked(state * 31 + c);
            long start = data.Position;
            int elements = shape.Aggregate(1, (a, b) => a * b);
            for (int i = 0; i < elements; ++i)
            {
                state = unchecked(1664525 * state + 1013904223);
                if (fp8) writer.Write((byte)((state >> 24 & 0x9f) + 32));
                else if (name.EndsWith("_scale_inv", StringComparison.Ordinal)) writer.Write((i % 3 + 2) / 32f);
                else writer.Write((name.EndsWith("norm.weight", StringComparison.Ordinal) ? 1f : 0f) +
                    ((int)(state >> 24) - 128) / 384f);
            }
            header[name] = JsonSerializer.SerializeToNode(new
            {
                dtype = fp8 ? "F8_E4M3" : "F32", shape, data_offsets = new[] { start, data.Position }
            });
            if (fp8) Add(name + "_scale_inv", [(shape[0] + 3) / 4, (shape[1] + 3) / 4]);
        }
    }
}
