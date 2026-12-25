using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InfiniteGPU.Compute.Models;

/// <summary>Continuous position bias has no stored grid. Use the window dimensions
/// from the description and account for each downsampling level at pretraining.</summary>
internal static class TimmWindows
{
    internal static void Apply(JsonElement config, JsonObject resolved, WeightSlice[] tensors)
    {
        if (config.TryGetProperty("model_args", out var args))
        {
            if (args.ValueKind != JsonValueKind.Object) throw Invalid();
            foreach (string field in new[] { "window_size", "pretrained_window_sizes" })
            {
                if (!args.TryGetProperty(field, out var value)) continue;
                if (config.TryGetProperty(field, out var direct) && !JsonElement.DeepEquals(direct, value))
                    throw Invalid();
                resolved[field] = JsonNode.Parse(value.GetRawText());
            }
        }
        bool continuous = tensors.Any(t => t.Name.EndsWith(".attention.self.logit_scale", StringComparison.Ordinal));
        if (!continuous) return;
        if (tensors.Any(t => t.Name.EndsWith(".relative_position_bias_table", StringComparison.Ordinal))) throw Invalid();
        if (!config.TryGetProperty("architecture", out var architecture) || architecture.ValueKind != JsonValueKind.String ||
            architecture.GetString()!.Split('_') is not [.., var window, var size] ||
            !window.StartsWith("window", StringComparison.Ordinal)) return;

        // The conventional suffix is windowN_resolution or windowNtoM_sourceToTarget.
        string[] windows = window["window".Length..].Split("to", StringSplitOptions.None);
        if (windows.Length is not (1 or 2)) throw Invalid();
        resolved["window_size"] ??= Positive(windows[^1]);
        if (windows.Length == 1 || resolved["pretrained_window_sizes"] != null) return;
        string[] resolutions = size.Split("to", StringSplitOptions.None);
        if (resolutions.Length != 2) throw Invalid();
        int training = Positive(windows[0]), resolution = Positive(resolutions[0]);
        var shape = tensors.SingleOrDefault(t => t.Name == "embeddings.patch_embeddings.projection.weight")?.Dimensions;
        if (shape is not [_, _, var patch, _] || patch < 1 || patch > resolution) throw Invalid();
        int grid = checked((int)((resolution - 1) / patch + 1));
        int levels = 1 + tensors.Count(t => t.Name.EndsWith(".downsample.reduction.weight", StringComparison.Ordinal));
        var scales = new JsonArray();
        for (int i = 0; i < levels; ++i)
        {
            scales.Add(Math.Min(training, grid));
            grid = (grid - 1) / 2 + 1;
        }
        resolved["pretrained_window_sizes"] = scales;
    }

    private static int Positive(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture,
        out int n) && n > 0 ? n : throw Invalid();

    private static NotSupportedException Invalid() =>
        new("The selected window encoder has incompatible position or window dimensions.");
}
