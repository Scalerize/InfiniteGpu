using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

public sealed partial record FlowConfiguration
{
    /// <summary>Bind the declared one-step sampler to the actual projection widths and layer stack.
    /// No externally supplied class path is loaded or invoked.</summary>
    public static FlowConfiguration FromWeights(IEnumerable<WeightSlice> tensors, JsonElement hyperparameters,
        int conditionTokens)
    {
        var parameters = hyperparameters.GetProperty("velocity_estimator_config").GetProperty("params");
        var sampler = hyperparameters.GetProperty("optim_config");
        if (sampler.GetProperty("stg_mf_sampling_method").GetString() != "euler" ||
            sampler.GetProperty("stg_mf_sampling_steps").GetInt32() != 1 ||
            parameters.GetProperty("norm_type").GetString() != "rmsnorm" ||
            !parameters.GetProperty("use_rmsnorm").GetBoolean() || !parameters.GetProperty("use_swiglu").GetBoolean() ||
            Int("num_modality_blocks") != 0 || Int("num_modalities") != 1 ||
            Int("num_cfg_scale_tokens") != 0 || Int("num_cfg_start_time_tokens") != 0 ||
            Int("num_cfg_end_time_tokens") != 0 ||
            parameters.EnumerateObject().Any(p => (p.Name.StartsWith("use_adaln_", StringComparison.Ordinal) ||
                p.NameEquals("use_rope")) && p.Value.GetBoolean()))
            throw new NotSupportedException(TensorProgram.Unknown);

        bool ema = hyperparameters.GetProperty("eval_ema").GetBoolean();
        string prefix = ema ? "velocity_estimator_ema.module." : "velocity_estimator.";
        var selected = tensors.Where(t => t.Name.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(t => t.Name[prefix.Length..], StringComparer.Ordinal);
        int hidden = Int("dim_hidden");
        int patch = Int("patch_size");
        int channels = Width("z_proj.weight", 1, 2);
        if (patch <= 0 || channels % patch != 0) throw new InvalidDataException(TensorProgram.Incomplete);
        var config = new FlowConfiguration(hyperparameters.GetProperty("num_latent").GetInt32(),
            channels / patch, Int("dim_cond_token"), conditionTokens, hidden, Int("num_self_heads"), Int("num_shared_blocks"),
            patch, Int("num_time_start_tokens"), Int("num_time_end_tokens"), Int("num_time_delta_tokens"),
            hyperparameters.GetProperty("latent_mean").GetDouble(), hyperparameters.GetProperty("latent_std").GetDouble(),
            hyperparameters.GetProperty("t_eps").GetDouble(), ema)
        {
            Expansion = Width("shared_blocks.0.mlp.w1.weight", 0, 2)
        };
        config.Validate();
        if (config.NumSharedBlocks > selected.Count) throw new InvalidDataException(TensorProgram.Incomplete);
        Expect("pos_mtx", config.Patches, hidden);
        if (config.TimeTokens != 0) Expect("cond_pos_mtx", config.TimeTokens, hidden);
        Linear("z_proj", hidden, channels);
        Linear("cond_embedder.y_proj.fc1", hidden, config.DimCondition);
        Linear("cond_embedder.y_proj.fc2", hidden, hidden);
        Time("time_start", config.TimeStartTokens);
        Time("time_end", config.TimeEndTokens);
        Time("time_delta", config.TimeDeltaTokens);
        for (int i = 0; i < config.NumSharedBlocks; i++)
        {
            var root = $"shared_blocks.{i}.";
            Expect(root + "attn_scale", hidden);
            Expect(root + "mlp_scale", hidden);
            Expect(root + "norm1.scale", hidden);
            Expect(root + "norm2.scale", hidden);
            Expect(root + "attn.rmsnorm_q.scale", hidden);
            Expect(root + "attn.rmsnorm_k.scale", hidden);
            Linear(root + "attn.linear_qkv", checked(3 * hidden), hidden);
            Linear(root + "attn.linear_out", hidden, hidden);
            Expect(root + "mlp.w1.weight", config.Expansion, hidden);
            Linear(root + "mlp.w2", hidden, config.Expansion);
            Expect(root + "mlp.w3.weight", config.Expansion, hidden);
        }
        Expect("modality_final_layers.0.norm.scale", hidden);
        Linear("modality_final_layers.0.linear", channels, hidden);
        return config;

        int Int(string name) => parameters.GetProperty(name).GetInt32();

        int Width(string name, int axis, int rank)
        {
            if (!selected.TryGetValue(name, out var tensor) || tensor.Dimensions.Length != rank ||
                tensor.Dimensions[axis] is < 1 or > int.MaxValue) throw new InvalidDataException(TensorProgram.Incomplete);
            return (int)tensor.Dimensions[axis];
        }

        void Expect(string name, params ReadOnlySpan<long> shape)
        {
            if (!selected.TryGetValue(name, out var tensor) || tensor.DType is not ("F32" or "BF16" or "F16") ||
                !tensor.Dimensions.AsSpan().SequenceEqual(shape)) throw new InvalidDataException(TensorProgram.Incomplete);
        }

        void Linear(string name, int output, int input)
        {
            Expect(name + ".weight", output, input);
            Expect(name + ".bias", output);
        }

        void Time(string name, int count)
        {
            if (count == 0) return;
            var root = "time_embedder_dict." + name;
            int width = Width(root + ".freqs", 0, 1);
            Expect(root + ".freqs", width);
            Linear(root + ".mlp.0", hidden, checked(2 * width));
            Linear(root + ".mlp.2", hidden, hidden);
        }
    }
}
