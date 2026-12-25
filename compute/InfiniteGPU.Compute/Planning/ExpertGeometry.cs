using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public enum ExpertPacking { Separate, Numbered, Stacked, FusedGateUp }

public readonly record struct ExpertKeys(string Gate, string? Up, string Down);

/// <summary>One route per selected expert and token. Each layer owns all its possible
/// destinations, while an individual forward evaluates only the selected experts.</summary>
public sealed record ExpertGeometry(int Count, int Selected, int Channels, int SharedChannels,
    string Pattern, ExpertPacking Packing, bool Normalize, string Activation,
    bool SparsePrefix = false, bool WeightSuffix = true, bool QueryKeyNorm = false, bool OutputBias = false,
    double Scale = 1)
{
    internal const string Implementation = "routed_experts";
    public bool Sigmoid { get; init; }
    public bool CorrectionBias { get; init; }
    public bool SharedAdditive { get; init; }
    public bool FloatRouter { get; init; }
    public int Groups { get; init; } = 1;
    public int SelectedGroups { get; init; } = 1;
    [JsonIgnore] public string SharedPrefix => SharedAdditive ? "shared_experts." : "shared_expert.";
    public bool Routed(int layer) => Pattern[layer] == 'e';
    [JsonIgnore] public bool Stacked => Packing is ExpertPacking.Stacked or ExpertPacking.FusedGateUp;

    public string Prefix(int layer, string model = "model.") =>
        FormattableString.Invariant($"{model}layers.{layer}.") + (SparsePrefix ? "block_sparse_moe." : "mlp.");

    public ExpertKeys Keys(string prefix, int expert)
    {
        string start = prefix + "experts.";
        if (!Stacked) start += FormattableString.Invariant($"{expert}.");
        if (Packing == ExpertPacking.Numbered)
            return new(start + "w1.weight", start + "w3.weight", start + "w2.weight");
        string suffix = WeightSuffix ? ".weight" : "";
        return Packing == ExpertPacking.FusedGateUp
            ? new(start + "gate_up_proj" + suffix, null, start + "down_proj" + suffix)
            : new(start + "gate_proj" + suffix, start + "up_proj" + suffix, start + "down_proj" + suffix);
    }

    internal void Validate(TransformerShape model)
    {
        if (Count < 1 || Selected < 1 || Selected > Count || Channels < 1 || SharedChannels < 0 ||
            Groups < 1 || SelectedGroups < 1 || SelectedGroups > Groups || Count % Groups != 0 ||
            Selected > Count / Groups * SelectedGroups || Groups > 1 && CorrectionBias && Count / Groups < 2 ||
            CorrectionBias && !Sigmoid || SharedAdditive && SharedChannels == 0 ||
            !double.IsFinite(Scale) || Scale <= 0 ||
            !Enum.IsDefined(Packing) || Pattern == null || Pattern.Length != model.Layers ||
            !Pattern.Contains('e') || Pattern.Any(c => c is not ('d' or 'e')) ||
            Packing == ExpertPacking.Numbered && !WeightSuffix ||
            Activation is not ("silu" or "swish" or "gelu" or "gelu_python" or "gelu_new" or "gelu_fast" or
                "gelu_pytorch_tanh" or "relu" or "relu2" or "quick_gelu" or "mish" or "tanh" or "sigmoid" or "identity" or "linear") ||
            model.Gated != null || model.Absolute != null || model.Hybrid != null ||
            model.FeedForwardBias || model.QueryKeyNorm != QueryKeyNorm || model.OutputBias != OutputBias)
            throw new InvalidDataException("Invalid sparse expert geometry or routing policy.");
        _ = checked((long)Count * Channels * model.Width * 3);
    }

    internal long SkippedElements(int width) => checked(3L * width * Channels * (Count - Selected));

    internal (long Peak, long Retained) ActivationBytes(TransformerShape model, LayerRange layers,
        long tokens, bool training, long common)
    {
        checked
        {
            int routed = Pattern.AsSpan(layers.Start, layers.Count).Count('e');
            int dense = layers.Count - routed;
            long sparseBytes = routed == 0 ? 0 : common + Workspace(model, tokens, training);
            long denseBytes = dense == 0 ? 0 : common + tokens * 4 * model.Expansion * sizeof(float);
            return (Math.Max(sparseBytes, denseBytes), training ? routed * sparseBytes + dense * denseBytes : 0);
        }
    }

    private long Workspace(TransformerShape model, long tokens, bool training)
    {
        checked
        {
            // FP32 logits + probabilities, top-k coefficients and 64-bit indices, host
            // grouping, device permutation and selected input/output rows. In training
            // each token's selected experts may retain the graph until backward.
            long assignments = tokens * Selected;
            long routing = 2L * tokens * Count * sizeof(float) + 96 * assignments + 2L * (Count + 1L) * sizeof(int);
            if (CorrectionBias || Groups > 1) routing += 6L * tokens * Count * sizeof(float);
            if (FloatRouter) routing += (tokens + Count) * model.Width * sizeof(float);
            long slots = training ? assignments : tokens;
            long fields = Activation is "gelu_new" or "gelu_fast" or "gelu_pytorch_tanh" ? 11 :
                Activation is "quick_gelu" or "mish" ? 6 : 4;
            long routed = slots * (fields * Channels + 3L * model.Width);
            long shared = SharedChannels == 0 ? 0 : tokens * (fields * SharedChannels + 2L * model.Width);
            // Inference releases each expert before the next, including the shared branch.
            long projections = training ? routed + shared : Math.Max(routed, shared);
            return routing + projections * sizeof(float);
        }
    }
}
