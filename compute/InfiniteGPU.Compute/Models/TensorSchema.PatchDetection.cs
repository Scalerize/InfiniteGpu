using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram PatchDetector(string root, long[] patch)
    {
        string stem = root + "embeddings.";
        int width = (int)patch[0], size = (int)patch[2];
        if (patch[1] != 3 || !Shape(stem + "cls_token", 3).AsSpan().SequenceEqual([1L, 1, width]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        ImageBias(stem + "patch_embeddings.projection", width);
        var tokens = Shape(stem + "detection_tokens", 3);
        int queries = (int)tokens[1];
        if (tokens[0] != 1 || tokens[2] != width) throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("num_detection_tokens", queries);
        var positions = Shape(stem + "position_embeddings", 3);
        int height = Number("image_size"), imageWidth = height;
        if (_config.TryGetProperty("image_size", out var imageSize) && imageSize.ValueKind == JsonValueKind.Array)
        {
            if (imageSize.GetArrayLength() != 2 || !imageSize[0].TryGetInt32(out height) ||
                !imageSize[1].TryGetInt32(out imageWidth)) throw new NotSupportedException(TensorProgram.Incomplete);
        }
        if (height <= 0 || imageWidth <= 0)
        {
            int side = SquareRoot(positions[1] - 1 - queries);
            height = imageWidth = checked(side * size);
        }
        int count = checked(1 + queries + height / size * (imageWidth / size));
        if (height < size || imageWidth < size || !positions.AsSpan().SequenceEqual([1L, count, width]))
            throw new NotSupportedException(TensorProgram.Incomplete);

        string encoder = root + "encoder.";
        string layers = encoder + "layer.";
        int depth = Count(layers, ".attention.attention.query.weight");
        int expansion = (int)Shape(layers + "0.intermediate.dense.weight", 2)[0];
        Dimension("intermediate_size", expansion);
        string? middle = null;
        foreach (var name in new[] { encoder + "interpolation.mid_position_embeddings", encoder + "mid_position_embeddings" })
        {
            if (!Has(name)) continue;
            if (middle != null || !Shape(name, 4).AsSpan().SequenceEqual([depth - 1L, 1, count, width]))
                throw new NotSupportedException(TensorProgram.Incomplete);
            middle = name;
        }
        if (_config.TryGetProperty("use_mid_position_embeddings", out var enabled) &&
            (enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || enabled.GetBoolean() != (middle != null)))
            throw new NotSupportedException(TensorProgram.Incomplete);

        for (int i = 0; i < depth; ++i)
        {
            string layer = $"{layers}{i}.";
            if (Has(layer + "mid_position_embeddings")) throw new NotSupportedException(TensorProgram.Incomplete);
            BindPatchLayer(layer, width, expansion);
        }
        ImageNorm(root + "layernorm", width);
        int maximum = width;
        var classes = Head("class_labels_classifier.layers.");
        var boxes = Head("bbox_predictor.layers.");
        if (classes.Output < 2 || boxes.Output != 4) throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("num_labels", classes.Output - 1);
        var resize = PatchDetectionResize.FromModel(_config, height, imageWidth, size);
        var geometry = new PatchDetectionGeometry(root, height / size, imageWidth / size, size, width,
            expansion, depth, Number("num_attention_heads"), queries, classes.Output, classes.Count, boxes.Count,
            maximum, middle, resize);
        geometry.Validate();
        Resolved["patch_detection"] = JsonSerializer.SerializeToNode(geometry, PatchDetectionGeometry.Options);
        return Model(PatchDetectionGeometry.Implementation, "object-detection");

        (int Count, int Output) Head(string name)
        {
            int n = Count(name, ".weight");
            if (Has(name + n + ".bias")) throw new NotSupportedException(TensorProgram.Incomplete);
            int input = width;
            for (int i = 0; i < n; ++i)
            {
                string layer = name + i;
                int output = (int)Shape(layer + ".weight", 2)[0];
                ImageLinear(layer, output, input);
                if (i + 1 < n) maximum = Math.Max(maximum, output);
                input = output;
            }
            return (n, input);
        }
    }

    private void BindPatchLayer(string layer, int width, int expansion, bool packed = false, PatchImageStack? stack = null)
    {
        string attention = layer + "attention.";
        var names = stack?.Projections ?? new ImageProjectionNames(ImageFeedForward.Dense, true);
        ImageNorm(layer + "layernorm_before", width);
        ImageNorm(layer + "layernorm_after", width);
        if (packed) ImageLinear(attention + "attention.qkv", checked(3 * width), width);
        else
        {
            ImageLinear(attention + names.Query, width, width);
            ImageLinear(attention + names.Key, width, width);
            ImageLinear(attention + names.Value, width, width);
        }
        ImageLinear(attention + names.Output, width, width);
        ImageLinear(layer + (stack?.Expand ?? "intermediate.dense"), expansion, width);
        ImageLinear(layer + (stack?.Contract ?? "output.dense"), width, expansion);
    }
}
