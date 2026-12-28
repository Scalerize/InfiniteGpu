using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>A portable decoder step always exposes both input and output buffers for every layer.</summary>
internal sealed partial record LibraryCall
{
    internal bool UsesCache => InputTree is { ValueKind: JsonValueKind.Object } tree &&
        tree.TryGetProperty("past_key_values", out var state) && state.ValueKind == JsonValueKind.Object &&
        state.TryGetProperty("cache", out _);

    private IEnumerable<JsonElement> CacheLeaves(JsonElement tree, JsonElement state)
    {
        if (Map(tree).Length != 3 || !tree.TryGetProperty("input_ids", out var tokens) ||
            !tree.TryGetProperty("attention_mask", out var attention) ||
            Constants is not { Count: 1 } || !Constants.TryGetValue("use_cache", out var flag) ||
            flag.ValueKind != JsonValueKind.True || Map(state).Length != 2 ||
            !state.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
            kind.GetString() is not ("static" or "dynamic") || !state.TryGetProperty("layers", out var pairs) ||
            pairs.ValueKind != JsonValueKind.Array || pairs.GetArrayLength() is < 1 or > 63)
            throw Invalid();

        var ids = FindInput(tokens);
        var mask = FindInput(attention);
        if (ids is not { Dtype: "int64", Shape: [var batch, { Size: 1 }] } ||
            mask is not { Dtype: "int64", Shape: [var same, { Symbol: { } context }] } ||
            batch != same || batch.Size == 0 || batch.Symbol == context) throw Invalid();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var leaves = new List<JsonElement>();
        int layer = 0;
        foreach (var pair in pairs.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2) throw Invalid();
            for (int j = 0; j < 2; j++)
            {
                if (pair[j].ValueKind != JsonValueKind.String) throw Invalid();
                leaves.Add(pair[j]);
                paths.Add(FormattableString.Invariant($"past_key_values.{layer}.{j}"));
            }
            layer++;
        }
        var key = FindInput(leaves[0]);
        if (key.Shape is not [var rows, { Size: > 0 }, var extent, { Size: > 0 }] || rows != batch ||
            !Float(key.Dtype) || Inputs.Any(p => p != ids && p != mask &&
                (p.Dtype != key.Dtype || !p.Shape.AsSpan().SequenceEqual(key.Shape)))) throw Invalid();
        if (kind.GetString() == "static")
        {
            if (extent.Size == null || extent.Size < Dimensions![context].Max || Relations != null) throw Invalid();
        }
        else if (extent.Symbol is not { } past || batch.Symbol == past || Relations is not { Count: 1 } ||
            !Relations.TryGetValue(context, out var rule) || rule != new DimensionRelation(past, 1, 1)) throw Invalid();
        if (OutputPaths == null || !Outputs.Contains("logits") || Outputs.Length != 1 + paths.Count ||
            OutputPaths.GetValueOrDefault("logits", "logits") != "logits" ||
            Outputs.Any(name => name != "logits" &&
                (!OutputPaths.TryGetValue(name, out var path) || !paths.Remove(path)))) throw Invalid();
        return leaves;
    }

    private LibraryArgument FindInput(JsonElement leaf) =>
        leaf.ValueKind == JsonValueKind.String && Inputs.FirstOrDefault(p => p.Name == leaf.GetString()) is { } found
            ? found : throw Invalid();

    private static bool Float(string type) => type is "float32" or "float16" or "bfloat16";

    private void CheckCacheResults(IEnumerable<CapturePort> outputs)
    {
        if (!UsesCache) return;
        var tree = InputTree!.Value;
        var mask = FindInput(tree.GetProperty("attention_mask"));
        var state = tree.GetProperty("past_key_values").GetProperty("cache");
        var key = FindInput(state.GetProperty("layers")[0][0]);
        var expected = key.Shape.ToArray();
        if (state.GetProperty("kind").GetString() == "dynamic") expected[2] = mask.Shape[1];
        foreach (var port in outputs)
        {
            if (port.Name == "logits")
            {
                if (!Float(port.Dtype) || port.Shape is not [var batch, { Size: 1 }, { Size: > 0 }] ||
                    batch != mask.Shape[0]) throw Invalid();
            }
            else if (port.Dtype != key.Dtype || !port.Shape.AsSpan().SequenceEqual(expected)) throw Invalid();
        }
    }
}
