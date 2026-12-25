using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class AxialImageChecks
{
    // Evaluate complete groups and batch normalization using explicit inference statistics.
    private static Expected Residual(StageContext context, ResidualImageGeometry model)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        var config = Configuration.Read<ResidualConfiguration>(context.Model);
        var weights = context.Weights;

        Tensor Conv(Tensor input, string name, int stride)
        {
            var filter = weights[name + ".convolution.weight"];
            long pad = filter.size(-1) / 2;
            int groups = checked((int)(input.size(1) / filter.size(1)));
            var z = nn.functional.conv2d(input, filter, weights.Optional(name + ".convolution.bias"),
                [stride, stride], [pad, pad], groups: groups);
            Tensor Channel(string field) => weights[name + ".normalization." + field].view(1, -1, 1, 1);
            var scaled = (z - Channel("running_mean")) / (Channel("running_var") + 1e-5).sqrt();
            return scaled * Channel("weight") + Channel("bias");
        }

        var settings = config.ImageSettings ?? Configuration.ReadOrDefault<ImageSettings>(context.Model, "preprocessor_config.json");
        if (settings.CenterCrop == null && settings.CropPct is > 0 and < 1 && model.Width < 384)
            settings = settings with { DoCenterCrop = true };
        var pixels = new ImageProcessor(context, settings).Load(model.Width, targetHeight: model.Height);
        var stem = Conv(pixels, model.Prefix + "embedder.embedder", 2).relu();
        for (int i = 0; i + 1 < model.StemLayers?.Length; ++i)
            stem = Conv(stem, model.Prefix + $"embedder.embedder.layers.{i}", 1).relu();
        var x = nn.functional.max_pool2d(stem, 3, 2, 1);
        var features = new List<Feature>();
        int block = 0;
        void Capture()
        {
            if (model.OutputBlocks?.Contains(block) == true) features.Add(Feature.Of(x.squeeze(0)));
        }
        Capture();
        for (int group = 0; group < config.Depths.Length && block < model.Units.Length; ++group)
        {
            for (int i = 0; i < config.Depths[group]; ++i)
            {
                string root = $"{model.Prefix}encoder.stages.{group}.layers.{i}.";
                int stride = i == 0 && (group > 0 || config.DownsampleInFirstStage) ? 2 : 1;
                var skip = weights.Has(root + "shortcut.convolution.weight") ? Conv(x, root + "shortcut", stride) : x;
                if (weights.Has(root + "shortcut.average.convolution.weight"))
                    skip = Conv(stride == 1 ? x : nn.functional.adaptive_avg_pool2d(x,
                        [(x.size(2) + 1) / 2, (x.size(3) + 1) / 2]), root + "shortcut.average", 1);
                bool compressed = weights.Has(root + "layer.2.convolution.weight");
                bool second = compressed && !config.DownsampleInBottleneck;
                var middle = Conv(x, root + "layer.0", second ? 1 : stride).relu();
                var result = Conv(middle, root + "layer.1", second ? stride : 1);
                if (compressed) result = Conv(result.relu(), root + "layer.2", 1);
                x = (result + skip).relu();
                block++;
            }
            Capture();
        }
        if (model.OutputBlocks != null) return new(features.ToArray(), true);
        if (model.Classes == 0) return new([Feature.Of(x.squeeze(0).flatten(1).transpose(0, 1))], false);
        var pooled = nn.functional.adaptive_avg_pool2d(x, [1L, 1]).flatten(1);
        return Scores(weights.Linear(pooled, "classifier.1"), config.Labels);
    }
}
