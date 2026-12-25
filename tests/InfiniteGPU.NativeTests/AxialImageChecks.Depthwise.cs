using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class AxialImageChecks
{
    // Keep channel-first tensors and evaluate each 1x1 projection as a convolution.
    private static Expected Depthwise(StageContext context, DepthwiseImageGeometry model)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        var config = Configuration.Read<DepthwiseImageConfiguration>(context.Model);
        var weights = context.Weights;
        Tensor Filter(Tensor input, string name, int stride, int groups = 1, int border = 0)
        {
            var kernel = weights[name + ".weight"];
            if (kernel.ndim == 2) kernel = kernel.unsqueeze(2).unsqueeze(3);
            return nn.functional.conv2d(input, kernel, weights.Optional(name + ".bias"),
                [stride, stride], [border, border], groups: groups);
        }
        Tensor Normalize(Tensor state, string name) => weights.Norm(state.permute(0, 2, 3, 1), name,
            model.Integrated ? config.LayerNormEps : 1e-6).permute(0, 3, 1, 2);
        var settings = config.ImageSettings ?? Configuration.ReadOrDefault<ImageSettings>(context.Model, "preprocessor_config.json");
        if (settings.CenterCrop == null && settings.CropPct is > 0 and < 1 && model.Width < 384)
            settings = settings with { DoCenterCrop = true };
        var input = new ImageProcessor(context, settings).Load(model.Width, targetHeight: model.Height);
        var features = new List<Feature>();
        void Capture(int block, Tensor values)
        {
            if (model.OutputBlocks?.Contains(block) != true) return;
            if (model.OutputNorms is { } norms) values = Normalize(values, norms[features.Count]);
            features.Add(Feature.Of(values.squeeze(0)));
        }
        Capture(-1, input);
        var roles = model.Kernels;
        var x = Normalize(Filter(input, model.Prefix + roles.Stem, model.Patch), model.Prefix + roles.StemNorm);
        Capture(0, x);
        for (int i = 0; i < model.Layers.Length; i++)
        {
            var layer = model.Layers[i];
            string key = layer.Prefix;
            if (layer.Reduction) x = Filter(Normalize(x, key + "0"), key + "1", layer.Kernel);
            else
            {
                var branch = Filter(x, key + roles.Depthwise, 1, layer.Channels, layer.Kernel / 2);
                var expanded = Filter(Normalize(branch, key + roles.LayerNorm), key + roles.Expand, 1).gelu();
                if (layer.ResponseNorm)
                {
                    var length = expanded.square().sum([2L, 3L], keepdim: true).sqrt();
                    var response = length / (length.mean([1L], keepdim: true) + 1e-6);
                    Tensor Vector(string name) => weights[key + "grn." + name].view(1, layer.Expansion, 1, 1);
                    expanded = expanded + expanded * response * Vector("weight") + Vector("bias");
                }
                var projected = Filter(expanded, key + roles.Project, 1);
                if (weights.Optional(key + roles.Scale) is { } scale)
                    projected = projected * scale.view(1, layer.Channels, 1, 1);
                x = x + projected;
            }
            Capture(i + 1, x);
        }
        if (model.OutputBlocks != null) return new(features.ToArray(), true);
        if (model.Classes == 0 && model.PooledNorm == null)
            return new([Feature.Of(x.flatten(2).transpose(1, 2).squeeze(0))], false);
        var summary = nn.functional.adaptive_avg_pool2d(x, [1L, 1]).flatten(2);
        if (model.Classes > 0)
        {
            var vector = weights.Norm(summary.squeeze(2), model.Prefix + "layernorm", config.LayerNormEps);
            return Scores(weights.Linear(vector, "classifier"), config.Labels);
        }
        var tokens = cat([summary, x.flatten(2)], 2).transpose(1, 2);
        var normalized = weights.Norm(tokens, model.PooledNorm!, config.LayerNormEps);
        return new([Feature.Of(normalized.squeeze(0))], false);
    }
}
