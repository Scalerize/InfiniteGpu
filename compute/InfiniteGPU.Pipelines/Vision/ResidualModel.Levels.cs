using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial class ResidualModel
{
    private PipelineReply RunUnits(ResidualImageGeometry model)
    {
        var settings = config.ImageSettings ?? Configuration.ReadOrDefault<ImageSettings>(stage.Model, "preprocessor_config.json");
        int width = settings.Dimension("shortest_edge", settings.Dimension("width", model.Width));
        model = model with { Width = width, Height = settings.Dimension("height", settings.Dimension("shortest_edge", model.Height)) };
        model.Validate();
        stage.OutputBlock(model.Blocks, model.Units.Length + 1);
        if (model.Width > stage.Limits.MaxImageSide ||
            model.Height > stage.Limits.MaxImageSide || (long)model.Width * model.Height > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid residual image stage.");
        int[] outputs = model.OutputBlocks ?? [];
        var maps = new ImageFeatureBuffer(stage, channelsLast: false);

        ResidualBlocks Bind(ModelWeights? weights) =>
            new(weights == null ? stage : stage with { Weights = weights }, model.Prefix, config.HiddenAct, false);

        Tensor x;
        if (stage.First)
        {
            using var scope = NewDisposeScope();
            using var section = stage.MultiBlockStage ? stage.Weights.Section(model.Prefix + "embedder.") : null;
            bool crop = settings.CenterCrop ?? (settings.CropPct is > 0 and < 1 && model.Width < 384);
            var input = new ImageProcessor(stage, settings with { DoCenterCrop = crop }).Load(width, targetHeight: model.Height);
            if (input.size(2) != model.Height || input.size(3) != width)
                throw new InvalidDataException("Unexpected processed image size.");
            x = Bind(section).Stem(input).MoveToOuterDisposeScope();
            maps.Validate(x, model.After(0));
        }
        else
        {
            int boundary = stage.Start - 1;
            x = maps.Resume(model.After(boundary), outputs.TakeWhile(i => i < boundary).Select(model.After).ToArray());
        }
        for (int i = Math.Max(0, stage.Start - 1); i < model.Units.Length && stage.Runs(i + 1); ++i)
        {
            if (maps.Count < outputs.Length && outputs[maps.Count] == i) maps.Add(x.alias());
            var unit = model.Units[i];
            using var section = stage.MultiBlockStage ? stage.Weights.Section(unit.Prefix) : null;
            x = Bind(section).Block(x, unit, model.Bottleneck, model.StrideFirst);
        }
        if (!stage.Last) return maps.Forward(x);
        if (model.OutputBlocks != null)
        {
            maps.Add(x);
            return maps.Encode(outputs.Length);
        }
        if (stage.Task == "image-feature-extraction")
            return FeatureMatrixOutput.Write(stage, x.flatten(2).transpose(1, 2));
        using var head = stage.MultiBlockStage ? stage.Weights.Section("classifier.1.") : null;
        var scores = (head ?? stage.Weights).Linear(x.mean([2, 3]), "classifier.1").softmax(-1);
        return Classification.Top(Neural.Floats(scores), config.Labels);
    }
}
