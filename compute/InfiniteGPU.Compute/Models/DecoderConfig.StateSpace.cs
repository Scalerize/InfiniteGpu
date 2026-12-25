using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SelectiveStateGeometry? StateSpace { get; init; }

    internal static DecoderConfig? BindStateSpace(JsonElement description, Dictionary<string, WeightSlice> tensors)
    {
        const string first = "layers.0.mixer.";
        const string signature = first + "A_log";
        string[] roots = tensors.Keys.Where(k => k.EndsWith(signature, StringComparison.Ordinal))
            .Select(k => k[..^signature.Length]).ToArray();
        if (roots.Length == 0) return null;
        if (roots.Length != 1 || description.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(TensorProgram.Incomplete);

        string root = roots[0], mixer = root + first;
        if (!tensors.ContainsKey(mixer + "x_proj.weight")) return null;
        if (!tensors.TryGetValue(root + "embeddings.weight", out var embedding) ||
            embedding.Dimensions is not [var rows, var width] ||
            tensors[mixer + "A_log"].Dimensions is not [var channels, var states] ||
            !tensors.TryGetValue(mixer + "dt_proj.weight", out var step) || step.Dimensions is not [_, var rank] ||
            !tensors.TryGetValue(mixer + "conv1d.weight", out var conv) || conv.Dimensions is not [_, 1, var kernel])
            throw new NotSupportedException(TensorProgram.Incomplete);

        int layers = tensors.Keys.Count(k => k.StartsWith(root + "layers.", StringComparison.Ordinal) &&
            k.EndsWith(".mixer.A_log", StringComparison.Ordinal));
        var state = new SelectiveStateGeometry(root, checked((int)states), checked((int)rank), checked((int)kernel),
            tensors.ContainsKey(mixer + "in_proj.bias"), tensors.ContainsKey(mixer + "conv1d.bias"),
            Flag("residual_in_fp32", true));
        bool tied = !tensors.ContainsKey(WeightLayout.Output);
        Check("num_hidden_layers", layers);
        Check("n_layer", layers);
        Check("hidden_size", width);
        Check("d_model", width);
        Check("intermediate_size", channels);
        Check("d_inner", channels);
        Check("vocab_size", rows);
        Check("state_size", states);
        Check("conv_kernel", kernel);
        if (!description.TryGetProperty("time_step_rank", out var rate) || rate.ValueKind != JsonValueKind.String ||
            rate.GetString() != "auto") Check("time_step_rank", rank);
        if (!description.TryGetProperty("hidden_size", out _) && !description.TryGetProperty("d_model", out _) ||
            !description.TryGetProperty("num_hidden_layers", out _) && !description.TryGetProperty("n_layer", out _) ||
            description.TryGetProperty("hidden_act", out var activation) && activation.GetString() is not ("silu" or "swish") ||
            Flag("use_bias", state.Bias) != state.Bias || Flag("use_conv_bias", state.ConvolutionBias) != state.ConvolutionBias ||
            !Flag("rms_norm", true) || Flag("bidirectional", false) || Flag("tie_word_embeddings", tied) != tied)
            throw new NotSupportedException(TensorProgram.Incomplete);

        var config = new DecoderConfig
        {
            ModelType = SelectiveStateGeometry.Implementation,
            NumHiddenLayers = layers, HiddenSize = checked((int)width), IntermediateSize = checked((int)channels),
            NumAttentionHeads = 0, NumKeyValueHeads = 0, HeadDim = 0,
            VocabSize = checked((int)rows), TieWordEmbeddings = tied,
            // There is no finite table of positions. The server and workload set the context budget.
            MaxPositionEmbeddings = description.TryGetProperty("max_position_embeddings", out var limit) &&
                limit.ValueKind != JsonValueKind.Null ? limit.GetInt32() : int.MaxValue,
            RmsNormEps = description.TryGetProperty("layer_norm_epsilon", out var epsilon) ? epsilon.GetDouble() : 1e-5,
            StateSpace = state, EosTokenId = description.TryGetProperty("eos_token_id", out var eos) &&
                eos.ValueKind != JsonValueKind.Null ? eos.Clone() : null
        };
        var bound = config.BindWeights(tensors);
        if (bound.Storage!.Encodings.Length < tensors.Count)
        {
            // Extra tensors in other towers are harmless. Never silently omit a second mixing operation.
            string layerRoot = bound.Shape.LayerPrefix;
            var expected = WeightLayout.Enumerate(bound.Shape, new(0, layers), false)
                .Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            if (tensors.Keys.Any(k => k.StartsWith(layerRoot, StringComparison.Ordinal) && !expected.Contains(k)))
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        return bound;

        void Check(string name, long expected)
        {
            if (description.TryGetProperty(name, out var item) &&
                (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out long value) || value != expected))
                throw new InvalidDataException(TensorProgram.Incomplete);
        }

        bool Flag(string name, bool fallback) => description.TryGetProperty(name, out var value) ? value.GetBoolean() : fallback;
    }

    private void ValidateStateSpace()
    {
        if (StateSpace == null || ModelType != SelectiveStateGeometry.Implementation || Storage == null ||
            Gated != null || ProjectionStorage != null || HeadDim != 0 || NumAttentionHeads != 0 ||
            RopeInterleaved || HiddenAct != "silu" || RopeScaling != null || RopeParameters != null ||
            PartialRotaryFactor != 1 || StoredRotaryAmplitude != null || Generation != null)
            throw new InvalidDataException(TensorProgram.Incomplete);
        var shape = Shape;
        shape.Validate();
        Storage.Validate(shape);
        CollectEndTokens(EosTokenId, null);
    }
}
