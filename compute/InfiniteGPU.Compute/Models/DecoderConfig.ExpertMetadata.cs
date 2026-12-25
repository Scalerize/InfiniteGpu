using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    private static DecoderConfig ExpertDescription(JsonElement description)
    {
        if (!description.TryGetProperty("model_type", out _) ||
            !description.TryGetProperty("intermediate_size", out _))
        {
            // A fully sparse decoder may only declare an expert width. Dense layers,
            // when present, are still verified against their own projection shapes.
            var values = JsonObject.Create(description)!;
            values["model_type"] ??= ExpertGeometry.Implementation;
            values["intermediate_size"] ??= values["moe_intermediate_size"]?.DeepClone()
                ?? throw new InvalidDataException("A feed-forward or expert width is required.");
            description = JsonSerializer.SerializeToElement(values);
        }
        try
        {
            return description.Deserialize<DecoderConfig>(ConfigJson)
                ?? throw new InvalidDataException(TensorProgram.Missing);
        }
        catch (JsonException cause)
        {
            throw new InvalidDataException("Missing or invalid sparse decoder dimensions.", cause);
        }
    }

    private static void CheckExpertPattern(JsonElement description, ReadOnlySpan<char> layers)
    {
        if (description.TryGetProperty("mlp_layer_types", out var kinds) && kinds.ValueKind != JsonValueKind.Null)
        {
            if (kinds.ValueKind != JsonValueKind.Array || kinds.GetArrayLength() != layers.Length)
                throw new InvalidDataException("Invalid MLP layer schedule.");
            for (int i = 0; i < layers.Length; i++)
                if (kinds[i].GetString() != (layers[i] == 'e' ? "sparse" : "dense"))
                    throw new InvalidDataException($"Expert routing metadata disagrees with layer {i}.");
        }
        if (description.TryGetProperty("first_k_dense_replace", out var first) && first.ValueKind != JsonValueKind.Null &&
            (!first.TryGetInt32(out int prefix) || (uint)prefix > layers.Length || layers[..prefix].Contains('e')))
            throw new InvalidDataException("Invalid dense layer prefix.");
        var dense = new HashSet<int>();
        if (description.TryGetProperty("mlp_only_layers", out var only) && only.ValueKind != JsonValueKind.Null)
        {
            if (only.ValueKind != JsonValueKind.Array) throw new InvalidDataException(TensorProgram.Incomplete);
            foreach (var item in only.EnumerateArray())
            {
                if (!item.TryGetInt32(out int index) || (uint)index >= layers.Length ||
                    layers[index] != 'd') throw new InvalidDataException("Invalid dense layer in the expert schedule.");
                dense.Add(index);
            }
        }
        if (!description.TryGetProperty("decoder_sparse_step", out var step) || step.ValueKind == JsonValueKind.Null) return;
        if (!step.TryGetInt32(out int stride) || stride < 1)
            throw new InvalidDataException("Invalid sparse layer interval.");
        for (int i = 0; i < layers.Length; ++i)
            if ((layers[i] == 'e') != ((i + 1) % stride == 0 && !dense.Contains(i)))
                throw new InvalidDataException($"Expert routing metadata disagrees with layer {i}.");
    }

    private static void CheckExpertTensors(DecoderConfig config, Dictionary<string, WeightSlice> tensors)
    {
        // Do not silently drop extra experts, score corrections, biases or shared projections.
        string prefix = config.Shape.LayerRoot + "layers.";
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in tensors.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal) && !config.IsPredictionLayer(key) &&
                (key.Contains(".mlp.", StringComparison.Ordinal) || key.Contains(".block_sparse_moe.", StringComparison.Ordinal)))
                keys.Add(key);
        foreach (var expected in WeightLayout.Enumerate(config.Shape, new(0, config.NumHiddenLayers), false))
        {
            if (!tensors.ContainsKey(expected.Name))
                throw new InvalidDataException($"The sparse decoder is missing {expected.Name}.");
            keys.Remove(expected.Name);
            if (tensors[expected.Name].DType == "U32")
            {
                var path = GroupedPacking.Prefix(expected.Name);
                keys.Remove(path + "scales");
                keys.Remove(path + "biases");
            }
        }
        if (keys.Count != 0)
            throw new NotSupportedException($"Unrecognized expert tensor {keys.First()}.");
    }
}
