using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using TorchSharp;
using static TorchSharp.torch;

internal static partial class AxialImageChecks
{
    private static Tensor ImageTokens(ModelWeights weights, AxialImageGeometry model, Tensor pixels, string stem)
    {
        string filter = stem + (model.Rotary ? "patch_embeddings" : "patch_embeddings.projection");
        var patches = nn.functional.conv2d(pixels, weights[filter + ".weight"],
            weights.Optional(filter + ".bias"), [model.PatchHeight, model.PatchWidth]).flatten(2).transpose(1, 2);
        var cls = weights[stem + "cls_token"];
        var tokens = cat([cls, patches], 1);
        if (model.PositionTable is { } grid)
        {
            var positions = weights[stem + "position_embeddings"];
            if (grid.Rows != model.Rows || grid.Columns != model.Columns)
            {
                var image = positions.narrow(1, 1, grid.Rows * grid.Columns).view(1, grid.Rows, grid.Columns, model.Channels);
                var resized = nn.functional.interpolate(image.permute(0, 3, 1, 2), [model.Rows, model.Columns],
                    mode: InterpolationMode.Bicubic, align_corners: false, antialias: grid.Antialias);
                positions = cat([positions.narrow(1, 0, 1), resized.flatten(2).transpose(1, 2)], 1);
            }
            tokens = tokens + positions;
        }
        if (model.Registers == 0) return tokens;
        return cat([tokens.narrow(1, 0, 1), weights[stem + "register_tokens"], tokens.narrow(1, 1, model.Patches)], 1);
    }

    private static Tensor Expansion(ModelWeights weights, AxialImageGeometry model, Tensor input, string path, string activation)
    {
        Tensor Activate(Tensor x) => activation == "silu" ? x * x.sigmoid() : x.gelu();
        if (weights.Has(path + "fc1.weight"))
            return weights.Linear(Activate(weights.Linear(input, path + "fc1")), path + "fc2");
        if (weights.Has(path + "weights_in.weight"))
        {
            // Validate packed SwiGLU by materializing the two branches independently.
            var matrix = weights[path + "weights_in.weight"];
            var bias = weights[path + "weights_in.bias"];
            long width = matrix.size(0) / 2;
            Tensor Slice(long start) => input.matmul(matrix.narrow(0, start, width).transpose(0, 1))
                + bias.narrow(0, start, width);
            var first = Slice(0);
            return weights.Linear(first * first.sigmoid() * Slice(width), path + "weights_out");
        }
        var values = weights.Linear(input, path + "up_proj");
        if (!weights.Has(path + "gate_proj.weight")) return weights.Linear(Activate(values), path + "down_proj");
        var gate = weights.Linear(input, path + "gate_proj");
        var hidden = model.Rotary ? Activate(gate) : gate.sigmoid() * gate;
        return weights.Linear(hidden * values, path + "down_proj");
    }

    private static Expected Scores(ModelWeights weights, AxialImageConfiguration config, AxialImageGeometry model, Tensor y)
    {
        var matrix = weights["classifier.weight"];
        var head = y.select(1, 0);
        if (matrix.size(1) > model.Channels)
        {
            var mean = y.narrow(1, model.Prefix, model.Patches).sum([1]) / model.Patches;
            head = cat([head, mean], 1);
        }
        var logits = head.matmul(matrix.transpose(0, 1));
        if (weights.Optional("classifier.bias") is { } bias) logits = logits + bias;
        return Scores(logits, config.Labels);
    }

    private static Expected Scores(Tensor logits, IReadOnlyDictionary<int, string>? names)
    {
        var scores = Neural.Floats(logits.softmax(-1));
        var labels = scores.Select((value, i) => new ScoredLabel(names?.GetValueOrDefault(i) ?? $"LABEL_{i}", value))
            .OrderByDescending(label => label.Score).Take(5).ToArray();
        return new([], false, Labels: labels);
    }
}
