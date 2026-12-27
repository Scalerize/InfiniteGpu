using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private sealed record PromptSettings(
        int HiddenSize, int VocabSize, int NumHiddenLayers, int IntermediateSize, int NumAttentionHeads,
        int NumKeyValueHeads, int HeadDim = 256, int GlobalHeadDim = 512, int? NumGlobalKeyValueHeads = null,
        int NumKvSharedLayers = 0, bool UseDoubleWideMlp = false,
        [property: JsonPropertyName("attention_k_eq_v")] bool SharedProjection = false,
        int SlidingWindow = 1024, int MaxPositionEmbeddings = 262144, string[]? LayerTypes = null,
        double RmsNormEps = 1e-6, bool AttentionBias = false, bool MlpBias = false,
        string HiddenActivation = "gelu_pytorch_tanh", string? UseBidirectionalAttention = "vision",
        PromptPositions? RopeParameters = null, Dictionary<string, PromptOverride>? PerLayerConfig = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record PromptOverride(int? HeadDim = null, int? NumKeyValueHeads = null);

    private sealed record PromptPositions(PromptRotation SlidingAttention, PromptRotation FullAttention);
    private sealed record PromptRotation(string RopeType, double RopeTheta, double PartialRotaryFactor = 1,
        double Factor = 1);

    private UnifiedPrompt BindUnifiedPrompt(JsonElement description, string root)
    {
        var config = ComponentCheckpoint.Read<PromptSettings>(description);
        int hidden = config.HiddenSize, count = config.NumHiddenLayers, heads = config.NumAttentionHeads;
        if (hidden is < 1 or > 65536 || count is < 1 or > 512 || heads is < 1 or > 1024 ||
            config.VocabSize is < 1 or > 16777216 || config.IntermediateSize is < 1 or > 1048576 ||
            config.NumKvSharedLayers < 0 || config.NumKvSharedLayers >= count ||
            config.SlidingWindow < 1 || config.MaxPositionEmbeddings < LtxGeometry.MaximumPrompt ||
            !double.IsFinite(config.RmsNormEps) || config.RmsNormEps <= 0 ||
            config.AttentionBias || config.MlpBias || config.UseBidirectionalAttention is not (null or "vision") ||
            config.HiddenActivation != "gelu_pytorch_tanh" ||
            config.LayerTypes is { } types && (types.Length != count || types[^1] != "full_attention"))
            throw new NotSupportedException("Unsupported unified prompt configuration.");

        var overrides = config.PerLayerConfig;
        if (overrides?.Any(pair => pair.Value is null || !int.TryParse(pair.Key, NumberStyles.None,
            CultureInfo.InvariantCulture, out int index) || (uint)index >= (uint)count ||
            index.ToString(CultureInfo.InvariantCulture) != pair.Key) == true)
            throw new NotSupportedException("Invalid layer override in a prompt tower.");
        var positions = config.RopeParameters ?? new PromptPositions(
            new("default", 10000), new("proportional", 1000000, .25));
        int unshared = count - config.NumKvSharedLayers;
        var layers = new UnifiedLayer[count];
        var last = new Dictionary<bool, int>();
        Matrix(root + "embed_tokens.weight", config.VocabSize, hidden);
        Vector(root + "norm.weight", hidden);
        for (int i = 0; i < count; ++i)
        {
            bool sliding = config.LayerTypes?[i] switch
            {
                "sliding_attention" => true,
                "full_attention" => false,
                null when config.LayerTypes == null => i + 1 != count && (i + 1) % 6 != 0,
                _ => throw new NotSupportedException("Unknown prompt attention type.")
            };
            bool tied = !sliding && config.SharedProjection;
            var change = overrides?.GetValueOrDefault(i.ToString(CultureInfo.InvariantCulture));
            int width = change?.HeadDim ?? (sliding || overrides != null ? config.HeadDim : config.GlobalHeadDim);
            int keys = change?.NumKeyValueHeads ??
                (tied && overrides == null ? config.NumGlobalKeyValueHeads : null) ?? config.NumKeyValueHeads;
            var rotation = sliding ? positions.SlidingAttention : positions.FullAttention;
            if (width is < 2 or > 8192 || width % 2 != 0 || keys < 1 || heads % keys != 0 ||
                rotation is null || rotation.RopeType is not ("default" or "proportional") ||
                rotation.RopeType == "default" && (rotation.Factor != 1 || rotation.PartialRotaryFactor != 1) ||
                !double.IsFinite(rotation.RopeTheta) || rotation.RopeTheta < 1 ||
                !double.IsFinite(rotation.Factor) || rotation.Factor < 1 ||
                !(rotation.PartialRotaryFactor is > 0 and <= 1))
                throw new NotSupportedException("Invalid grouped attention or rotation in a unified prompt layer.");
            int source = i;
            if (i < unshared) last[sliding] = i;
            else
            {
                if (!last.TryGetValue(sliding, out source) || layers[source].HeadWidth != width ||
                    layers[source].KeyHeads != keys)
                    throw new NotSupportedException("A shared attention layer has no compatible key and value source.");
                layers[source] = layers[source] with { LastConsumer = i };
            }
            int expansion = config.IntermediateSize * (i >= unshared && config.UseDoubleWideMlp ? 2 : 1);
            layers[i] = new(sliding, width, keys, tied, source, i, expansion, rotation.RopeTheta,
                rotation.Factor, (int)(rotation.PartialRotaryFactor * width / 2));
            ValidatePromptLayer(root + $"layers.{i}.", layers[i], source == i, hidden, heads);
        }
        return new(hidden, heads, config.SlidingWindow, config.RmsNormEps, layers);
    }

    private void ValidatePromptLayer(string root, UnifiedLayer layer, bool producer, int hidden, int heads)
    {
        string attention = root + "self_attn.";
        int width = layer.HeadWidth, keys = width * layer.KeyHeads;
        Vector(root + "layer_scalar", 1);
        foreach (string part in new[] { "input", "post_attention", "pre_feedforward", "post_feedforward" })
            Vector(root + part + "_layernorm.weight", hidden);
        Vector(attention + "q_norm.weight", width);
        BiasFreeVideoLinear(attention + "q_proj", heads * width, hidden);
        BiasFreeVideoLinear(attention + "o_proj", hidden, heads * width);
        if (producer)
        {
            Vector(attention + "k_norm.weight", width);
            BiasFreeVideoLinear(attention + "k_proj", keys, hidden);
            if (!layer.KeyEqualsValue) BiasFreeVideoLinear(attention + "v_proj", keys, hidden);
        }
        if (!producer && (Has(attention + "k_norm.weight") || Has(attention + "k_proj.weight")) ||
            (!producer || layer.KeyEqualsValue) && Has(attention + "v_proj.weight") || Has(attention + "v_norm.weight"))
            throw new NotSupportedException("Shared attention contains conflicting projections.");
        BiasFreeVideoLinear(root + "mlp.gate_proj", layer.Expansion, hidden);
        BiasFreeVideoLinear(root + "mlp.up_proj", layer.Expansion, hidden);
        BiasFreeVideoLinear(root + "mlp.down_proj", hidden, layer.Expansion);
    }
}
