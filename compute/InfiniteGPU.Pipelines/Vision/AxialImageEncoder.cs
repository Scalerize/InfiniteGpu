using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record AxialImageConfiguration(AxialImageGeometry? AxialImage, double LayerNormEps = 1e-5,
    string HiddenAct = "gelu", [property: JsonPropertyName("id2label")] Dictionary<int, string>? Labels = null,
    string ModelType = "");

/// <summary>Extract final tokens or the requested backbone levels using the same ordered
/// activation frames as depth estimation and image-conditioned generation.</summary>
internal sealed class AxialImageEncoder(StageContext stage, AxialImageConfiguration config)
{
    internal PipelineReply Run()
    {
        if (config.AxialImage == null)
        {
            // Previously materialized checkpoints can predate explicit grid metadata.
            if (config.ModelType != AxialImageGeometry.Learned) throw new InvalidDataException("Missing image position grid.");
            var legacy = new VisionTransformer(stage, Configuration.Read<VisionConfiguration>(stage.Model));
            return stage.Section == null ? legacy.Run() : legacy.RunSection();
        }
        var processor = new ImageProcessor(stage);
        var settings = processor.Settings;
        var model = config.AxialImage.WithSize(settings.DoCenterCrop ? settings.CropSize : settings.Size);
        if (stage.Start < 0 || stage.Start >= model.Blocks || stage.End <= stage.Start ||
            stage.Last != stage.Runs(model.Blocks - 1) || model.Width > stage.Limits.MaxImageSide ||
            stage.Task == "image-classification" && model.Classifier == null ||
            model.Height > stage.Limits.MaxImageSide || (long)model.Width * model.Height > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid image stage or image resolution.");
        var levels = new VisionLevels(stage, VisionConfiguration.FromGrid(model, config.LayerNormEps, config.HiddenAct),
            stage.MultiBlockStage);
        if (stage.Section != null) return levels.Section(model.Tokens, ActivationLimit.Integers(2), Patches);
        Tensor grid, state;
        if (stage.First)
        {
            using var pixels = processor.Load(model.Width, targetHeight: model.Height);
            if (pixels.size(2) != model.Height || pixels.size(3) != model.Width)
                throw new InvalidDataException("Unexpected processed image size.");
            state = levels.Embed(pixels);
            grid = tensor(new[] { model.Rows, model.Columns });
        }
        else
        {
            (grid, state) = levels.Resume(model.Tokens, ActivationLimit.Integers(2));
            Patches(grid);
        }
        var features = levels.Encode(grid, state, model.Patches, stage.Last);
        if (features == null) return new(Format: "igpa");
        using var section = levels.Head();
        var weights = section ?? stage.Weights;
        var maps = new Tensor[features.Count];
        var classes = model.ClassTokens ? new float[features.Count][] : null;
        for (int i = 0; i < features.Count; i++)
        {
            var output = features[i];
            if (model.Normalize || model.Rotary && model.Levels[i] == model.Layers)
                output = weights.Norm(output, model.FinalNormName, config.LayerNormEps);
            if (stage.Task == "image-classification")
            {
                var vector = VisionTransformer.ClassVector(output, model.Prefix, model.Classifier!.PoolPatches);
                var scores = weights.Linear(vector, "classifier").softmax(-1);
                return Classification.Top(Neural.Floats(scores), config.Labels);
            }
            if (!model.Backbone) return FeatureMatrixOutput.Write(stage, output);
            if (classes != null) classes[i] = Neural.Floats(output.select(1, 0));
            var tokens = !model.Rotary && !model.Reshape ? output : output.narrow(1, model.Prefix, model.Patches);
            maps[i] = model.Reshape ? tokens.transpose(1, 2).reshape(model.Channels, model.Rows, model.Columns)
                : tokens.squeeze(0);
        }
        return ImageFeatureMaps.Encode(maps, classes);

        int Patches(Tensor metadata)
        {
            if (metadata.dtype != ScalarType.Int32 || metadata.shape is not [2] ||
                metadata[0].item<int>() != model.Rows || metadata[1].item<int>() != model.Columns)
                throw new InvalidDataException("The image position grid changed between stages.");
            return model.Patches;
        }
    }
}
