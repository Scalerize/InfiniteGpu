using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    public ExpertGeometry? Experts { get; init; }

    internal static CheckpointBinding? BindExperts(JsonElement description, Dictionary<string, WeightSlice> tensors)
    {
        if (!tensors.ContainsKey(WeightLayout.Embedding) ||
            !tensors.Keys.Any(k => k.StartsWith("model.layers.", StringComparison.Ordinal) &&
                k.Contains(".experts.", StringComparison.Ordinal))) return null;

        var resolved = BindExpertLayers(ExpertDescription(description), description, tensors);
        var network = new PipelineNetwork(PipelineFamily.Causal, resolved.NumHiddenLayers, resolved.HiddenSize,
            resolved.IntermediateSize, resolved.NumAttentionHeads, resolved.MaxPositionEmbeddings);
        return new(new(ExpertGeometry.Implementation, ["text-generation"]), network,
            JsonSerializer.SerializeToUtf8Bytes(resolved, ConfigJson)) { Decoder = resolved };
    }

    private static DecoderConfig BindExpertLayers(DecoderConfig config, JsonElement description,
        Dictionary<string, WeightSlice> tensors)
    {
        string model = config.Delta?.Prefix ?? config.Tower?.Root ?? "model.";
        if (config.NumHiddenLayers < 1 || config.NumHiddenLayers > tensors.Count ||
            config.NumAttentionHeads <= 0 || config.NumKeyValueHeads <= 0)
            throw new InvalidDataException(TensorProgram.Incomplete);
        string? scoring = Text("scoring_func"), method = Text("topk_method"), precision = Text("moe_router_dtype");
        int groups = Number("n_group", 1);
        if (scoring is not (null or "softmax" or "sigmoid") ||
            method is not (null or "greedy" or "noaux_tc" or "group_limited_greedy") ||
            precision is not (null or "float32" or "bfloat16" or "float16") ||
            groups > 1 && method is not ("noaux_tc" or "group_limited_greedy"))
            throw new NotSupportedException("This checkpoint requires an unsupported expert scoring or grouping rule.");

        var layers = new char[config.NumHiddenLayers];
        for (int i = 0; i < layers.Length; ++i)
        {
            string key = FormattableString.Invariant($"{model}layers.{i}.");
            bool sparse = tensors.ContainsKey(key + "block_sparse_moe.gate.weight");
            bool standard = tensors.ContainsKey(key + "mlp.gate.weight");
            if (sparse && standard) throw new InvalidDataException("Multiple expert routers in one layer.");
            layers[i] = sparse || standard ? 'e' : 'd';
        }
        CheckExpertPattern(description, layers);
        int first = Array.IndexOf(layers, 'e');
        if (first < 0) throw new NotSupportedException("Missing the linear gate for the supplied experts.");
        string root = FormattableString.Invariant($"{model}layers.{first}.");
        bool block = tensors.ContainsKey(root + "block_sparse_moe.gate.weight");
        string prefix = root + (block ? "block_sparse_moe." : "mlp.");
        int count = Dimension(prefix + "gate.weight", 2, 0);
        if (Number("num_experts", count) != count || Number("num_local_experts", count) != count ||
            Number("n_routed_experts", count) != count)
            throw new InvalidDataException("The expert count does not match the output channels of the router.");
        int selected = Number("num_experts_per_tok", 0);
        if (selected < 1 || selected > count)
            throw new InvalidDataException("The model needs a valid num_experts_per_tok for top-k routing.");

        string stem = prefix + "experts.";
        (ExpertPacking packing, bool suffix, string gate) = tensors.ContainsKey(stem + "0.w1.weight")
            ? (ExpertPacking.Numbered, true, stem + "0.w1.weight")
            : tensors.ContainsKey(stem + "0.gate_proj.weight")
            ? (ExpertPacking.Separate, true, stem + "0.gate_proj.weight")
            : Stacked(stem, tensors);
        bool single = packing is ExpertPacking.Numbered or ExpertPacking.Separate;
        int gateRows = Dimension(gate, single ? 2 : 3, single ? 0 : 1);
        int channels = packing == ExpertPacking.FusedGateUp ? gateRows / 2 : gateRows;
        bool additive = tensors.ContainsKey(prefix + "shared_experts.gate_proj.weight");
        string sharedKey = prefix + (additive ? "shared_experts." : "shared_expert.") + "gate_proj.weight";
        int shared = tensors.ContainsKey(sharedKey) ? Dimension(sharedKey, 2, 0) : 0;
        bool correction = tensors.ContainsKey(prefix + "gate.e_score_correction_bias");
        if (correction != (method == "noaux_tc") || correction && scoring != "sigmoid")
            throw new InvalidDataException("Expert score correction disagrees with the routing rule.");
        if (Number("moe_intermediate_size", channels) != channels ||
            Number("shared_expert_intermediate_size", shared) != shared ||
            (shared > 0 && !additive) != tensors.ContainsKey(prefix + "shared_expert_gate.weight") ||
            additive && shared % channels != 0 ||
            description.TryGetProperty("n_shared_experts", out var declared) && declared.ValueKind != JsonValueKind.Null &&
                (long)declared.GetInt32() * channels != shared)
            throw new InvalidDataException("Expert widths or shared-expert gate disagree with the checkpoint.");
        bool normalize = description.TryGetProperty("norm_topk_prob", out var norm) && norm.ValueKind != JsonValueKind.Null
            ? norm.GetBoolean() : config.Delta != null || shared == 0;
        double scale = description.TryGetProperty("routed_scaling_factor", out var factor) && factor.ValueKind != JsonValueKind.Null
            ? factor.GetDouble() : 1;
        var experts = new ExpertGeometry(count, selected, channels, shared, new string(layers), packing,
            normalize, config.HiddenAct, block, suffix, config.Delta != null || tensors.ContainsKey(root + "self_attn.q_norm.weight"),
            tensors.ContainsKey(root + "self_attn.o_proj.bias"), scale)
        {
            Sigmoid = scoring == "sigmoid", CorrectionBias = correction, SharedAdditive = additive,
            FloatRouter = precision == "float32", Groups = groups, SelectedGroups = Number("topk_group", groups)
        };
        var candidate = config with
        {
            ModelType = ExpertGeometry.Implementation, Experts = experts, Storage = null,
            AttentionBias = config.Latent == null ? tensors.ContainsKey(root + "self_attn.q_proj.bias") : config.AttentionBias,
            UseSlidingWindow = config.UseSlidingWindow || block && config.SlidingWindow > 0
        };
        candidate.Shape.Validate();
        CheckExpertTensors(candidate, tensors);
        return candidate.BindWeights(tensors);

        string? Text(string name) => description.TryGetProperty(name, out var item) ? item.GetString() : null;
        int Number(string name, int fallback) =>
            description.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
                ? value.GetInt32() : fallback;
        int Dimension(string key, int rank, int axis) =>
            tensors.TryGetValue(key, out var tensor) && tensor.Dimensions.Length == rank &&
            tensor.Dimensions[axis] is > 0 and <= int.MaxValue ? (int)tensor.Dimensions[axis] :
                throw new InvalidDataException($"Missing or incompatible expert projection {key}.");
    }

    private static (ExpertPacking Packing, bool Suffix, string Gate) Stacked(string stem,
        Dictionary<string, WeightSlice> tensors)
    {
        foreach (var suffix in new[] { ".weight", "" })
        {
            string fused = stem + "gate_up_proj" + suffix;
            if (tensors.ContainsKey(fused)) return (ExpertPacking.FusedGateUp, suffix.Length > 0, fused);
            string separate = stem + "gate_proj" + suffix;
            if (tensors.ContainsKey(separate)) return (ExpertPacking.Stacked, suffix.Length > 0, separate);
        }
        throw new NotSupportedException("The expert gate, up or down projections are not recognized.");
    }
}
