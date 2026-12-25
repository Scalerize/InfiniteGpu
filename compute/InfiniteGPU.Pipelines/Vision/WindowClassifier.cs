using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record WindowConfiguration(WindowGeometry WindowGeometry, string HiddenAct = "gelu",
    double LayerNormEps = 1e-5, [property: JsonPropertyName("id2label")] Dictionary<int, string>? Labels = null,
    ImageSettings? ImageSettings = null);

internal sealed class WindowClassifier(StageContext stage, WindowConfiguration config)
{
    internal PipelineReply Run()
    {
        var grid = config.WindowGeometry;
        grid.ValidateImage();
        int width = grid.Image?.Width ?? grid.Resolution;
        if (stage.Start < 0 || stage.Start >= grid.ImageBlocks || stage.End <= stage.Start ||
            stage.Last != stage.Runs(grid.ImageBlocks - 1) || width > stage.Limits.MaxImageSide ||
            grid.Resolution > stage.Limits.MaxImageSide || (long)width * grid.Resolution > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid windowed image stage.");
        var maps = new ImageFeatureBuffer(stage, channelsLast: true);
        var levels = grid.Image?.Outputs ?? [];
        bool sequential = stage.MultiBlockStage && grid.Image != null;
        Tensor state;
        if (stage.First)
        {
            using var scope = NewDisposeScope();
            using var section = sequential ? stage.Weights.Section(key => grid.ImageBlock(key) == 0) : null;
            var weights = section ?? stage.Weights;
            var pixels = new ImageProcessor(stage, config.ImageSettings).Load(width, targetHeight: grid.Resolution);
            if (pixels.size(2) != grid.Resolution || pixels.size(3) != width)
                throw new InvalidDataException("Unexpected processed image size.");
            string prefix = grid.Root + "embeddings.";
            string patch = prefix + "patch_embeddings.projection";
            long padH = (long)grid.Height * grid.StrideY - grid.Resolution, padW = (long)grid.Width * grid.StrideX - width;
            if ((padH | padW) != 0) pixels = nn.functional.pad(pixels, new long[] { 0, padW, 0, padH });
            var projection = nn.functional.conv2d(pixels, weights[patch + ".weight"],
                weights.Optional(patch + ".bias"), [grid.StrideY, grid.StrideX]);
            state = weights.Norm(projection.permute(0, 2, 3, 1), prefix + "norm", grid.Image == null ? config.LayerNormEps : 1e-5)
                .MoveToOuterDisposeScope();
            maps.Validate(state, grid.After(0));
            if (grid.Image?.PositionTable == true)
                state.add_(weights[prefix + "position_embeddings"].view(state.shape));
            if (levels is [{ Block: 0 } level, ..])
                maps.Add((level.Norm == null ? state.alias() : weights.Norm(state, level.Norm, 1e-5)).MoveToOuterDisposeScope());
        }
        else
        {
            var prior = levels.TakeWhile(level => level.Block < stage.Start)
                .Select(level => grid.After(level.Block, beforeMerge: true)).ToArray();
            state = maps.Resume(grid.After(stage.Start - 1), prior);
        }

        state = new WindowEncoder(stage, grid, config.LayerNormEps, config.HiddenAct).Transform(state, maps);
        if (!stage.Last) return maps.Forward(state);
        if (grid.Pyramid) return maps.Encode(levels.Length);
        using var head = sequential ? stage.Weights.Section(key => grid.ImageBlock(key) == grid.ImageBlocks - 1) : null;
        var output = head ?? stage.Weights;
        var normalized = output.Norm(state.flatten(1, 2), grid.Root + "layernorm", config.LayerNormEps);
        if (stage.Task == "image-feature-extraction")
            return FeatureMatrixOutput.Write(stage, normalized);
        var logits = output.Linear(normalized.mean([1]), "classifier");
        return Classification.Top(Neural.Floats(logits.softmax(-1)), config.Labels);
    }
}
