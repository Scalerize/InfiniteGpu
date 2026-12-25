using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

/// <summary>Dense reference for small fixtures. It uses full attention score matrices and
/// a single global response reduction, independently of the worker's row tiling.</summary>
internal sealed class ImageClassificationReference(StageContext stage)
{
    private readonly ModelWeights _weights = stage.Weights;

    internal float[] Evaluate(bool patches)
    {
        using var scope = NewDisposeScope();
        var result = patches ? PatchClassifier() : DepthwiseClassifier();
        return Neural.Floats(stage.Task == "image-classification" ? result.softmax(-1) : result);
    }

    private Tensor DepthwiseClassifier()
    {
        var config = Configuration.Read<DepthwiseImageConfiguration>(stage.Model);
        var shape = config.DepthwiseImage;
        string stem = shape.Prefix + "embeddings.";
        var pixels = new ImageProcessor(stage).Load(shape.Width, targetHeight: shape.Height);
        var y = _weights.Norm(Convolve(pixels, stem + "patch_embeddings", shape.Patch).permute(0, 2, 3, 1),
            stem + "layernorm", 1e-6);
        foreach (var layer in shape.Layers)
        {
            string key = layer.Prefix;
            if (layer.Reduction)
            {
                var x = _weights.Norm(y, key + "0", 1e-6);
                y = Convolve(x.permute(0, 3, 1, 2), key + "1", layer.Kernel).permute(0, 2, 3, 1);
                continue;
            }

            var filtered = Convolve(y.permute(0, 3, 1, 2), key + "dwconv", 1, layer.Kernel / 2, layer.Channels);
            var normalized = _weights.Norm(filtered.permute(0, 2, 3, 1), key + "layernorm", 1e-6);
            var hidden = _weights.Linear(normalized, key + "pwconv1").gelu();
            if (layer.ResponseNorm)
            {
                var channel = hidden.square().sum([1L, 2], keepdim: true).sqrt();
                var response = channel / (channel.mean([-1], keepdim: true) + 1e-6);
                hidden = _weights[key + "grn.weight"] * (hidden * response) + _weights[key + "grn.bias"] + hidden;
            }
            var output = _weights.Linear(hidden, key + "pwconv2");
            if (_weights.Optional(key + "layer_scale_parameter") is { } scale) output = output * scale;
            y = y + output;
        }
        if (stage.Task == "image-feature-extraction") return y;
        var features = _weights.Norm(y.mean([1, 2]), shape.Prefix + "layernorm", config.LayerNormEps);
        return _weights.Linear(features, "classifier");
    }

    private Tensor PatchClassifier()
    {
        var config = Configuration.Read<VisionConfiguration>(stage.Model);
        var shape = config.PatchImage!;
        string stem = shape.Root + "embeddings.";
        var pixels = new ImageProcessor(stage).Load(shape.ImageSize);
        var patches = Convolve(pixels, stem + "patch_embeddings.projection", shape.Patch);
        var tokens = cat([_weights[stem + "cls_token"], patches.flatten(2).transpose(1, 2)], 1);
        if (shape.Absolute) tokens = tokens + _weights[stem + "position_embeddings"];
        int channels = shape.Width / shape.Heads;
        var rows = new long[shape.Tokens * shape.Tokens];
        int span = 2 * shape.Side - 1;
        for (int i = 0; i < shape.Tokens; i++)
        for (int j = 0; j < shape.Tokens; j++)
        {
            int dx = (i - 1) % shape.Side - (j - 1) % shape.Side;
            int dy = (i - 1) / shape.Side - (j - 1) / shape.Side;
            rows[i * shape.Tokens + j] = i == 0 ? span * span + (j == 0 ? 2 : 0) :
                j == 0 ? span * span + 1 : (dy + shape.Side - 1) * span + dx + shape.Side - 1;
        }
        var offsets = tensor(rows);
        for (int i = 0; i < shape.Layers; ++i)
        {
            string layer = $"{shape.Root}encoder.layer.{i}.";
            string attention = layer + "attention.attention.";
            var norm = _weights.Norm(tokens, layer + "layernorm_before", config.LayerNormEps);
            Tensor Split(string name) => _weights.Linear(norm, attention + name)
                .view(shape.Tokens, shape.Heads, channels).transpose(0, 1);
            var logits = Split("query").matmul(Split("key").transpose(1, 2)) / Math.Sqrt(channels);
            foreach (var prefix in new[] { shape.Root + "encoder.", attention })
            {
                if (_weights.Optional(prefix + "relative_position_bias.relative_position_bias_table") is not { } table) continue;
                var mask = table.index_select(0, offsets).transpose(0, 1).view(shape.Heads, shape.Tokens, shape.Tokens);
                logits = logits + mask;
            }
            var attended = logits.softmax(-1).matmul(Split("value")).transpose(0, 1).reshape(1, shape.Tokens, shape.Width);
            tokens = tokens + _weights.Linear(attended, layer + "attention.output.dense") * _weights[layer + "lambda_1"];
            var input = _weights.Norm(tokens, layer + "layernorm_after", config.LayerNormEps);
            var hidden = _weights.Linear(input, layer + "intermediate.dense").gelu();
            tokens = tokens + _weights.Linear(hidden, layer + "output.dense") * _weights[layer + "lambda_2"];
        }
        if (stage.Task == "image-feature-extraction") return tokens;
        var pooled = tokens.narrow(1, 1, shape.Tokens - 1).mean([1]);
        var features = _weights.Norm(pooled, shape.Root + "pooler.layernorm", config.LayerNormEps);
        return _weights.Linear(features, "classifier");
    }

    private Tensor Convolve(Tensor x, string name, int stride, int padding = 0, int groups = 1) =>
        nn.functional.conv2d(x.contiguous(), _weights[name + ".weight"], _weights[name + ".bias"],
            [stride, stride], [padding, padding], groups: groups);
}
