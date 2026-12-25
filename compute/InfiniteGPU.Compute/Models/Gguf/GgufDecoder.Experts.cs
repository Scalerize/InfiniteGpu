using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public static partial class GgufDecoder
{
    private static ExpertGeometry? Experts(GgufHeader header, Dictionary<string, GgufTensor> directory,
        int layers, bool queryKeyNorm, bool outputBias)
    {
        string prefix = header.Architecture + ".";
        int Int(string name, int? fallback = null) => header.Number(prefix + name, fallback);
        int count = Int("expert_count", 0);
        if (count == 0) return null;
        int selected = Int("expert_used_count");
        if (count < 1 || selected < 1 || selected > count)
            throw new InvalidDataException("Invalid GGUF expert count or number of active experts per token.");
        if (Int("expert_gating_func", 1) is not (0 or 1) ||
            Int("expert_group_count", 0) > 1 || Int("expert_group_used_count", 0) > 1 ||
            Int("expert_latent_length", 0) != 0 || header.Fields.ContainsKey(prefix + "swiglu_clamp_exp"))
            throw new NotSupportedException("Unsupported GGUF expert grouping, scoring or activation.");

        var pattern = new char[layers];
        for (int layer = 0; layer < layers; ++layer)
            pattern[layer] = directory.ContainsKey($"blk.{layer}.ffn_gate_inp.weight") ? 'e' : 'd';
        int first = Array.IndexOf(pattern, 'e');
        if (first < 0) throw new InvalidDataException("Missing GGUF expert router.");
        string root = FormattableString.Invariant($"blk.{first}.");
        bool fused = directory.ContainsKey(root + "ffn_gate_up_exps.weight");
        if (!directory.TryGetValue(root + "ffn_down_exps.weight", out var down) ||
            down.Dimensions is not [var experts, _, var channels] || experts != count ||
            Int("expert_feed_forward_length", checked((int)channels)) != channels)
            throw new InvalidDataException("The GGUF expert dimensions disagree with the routing metadata.");

        int shared = 0;
        if (directory.TryGetValue(root + "ffn_gate_shexp.weight", out var gate))
        {
            if (gate.Dimensions.Length != 2 || !directory.ContainsKey(root + "ffn_gate_inp_shexp.weight"))
                throw new NotSupportedException("The GGUF shared expert must have an input gate.");
            shared = checked((int)gate.Dimensions[0]);
        }
        if (Int("expert_shared_feed_forward_length", shared) != shared)
            throw new InvalidDataException("The shared-expert dimensions disagree with the GGUF metadata.");
        bool normalize = header.Flag(prefix + "expert_weights_norm",
            shared == 0 || header.Fields.ContainsKey(prefix + "ssm.state_size"));
        double scale = header.Real(prefix + "expert_weights_scale", 1);
        return new(count, selected, (int)channels, shared, new string(pattern),
            fused ? ExpertPacking.FusedGateUp : ExpertPacking.Stacked, normalize, "silu",
            QueryKeyNorm: queryKeyNorm, OutputBias: outputBias, Scale: scale);
    }
}
