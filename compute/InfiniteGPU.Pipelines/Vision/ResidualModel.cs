using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record ResidualConfiguration
{
    public required int[] Depths { get; init; }
    public ResidualImageGeometry? ResidualImage { get; init; }
    public ImageSettings? ImageSettings { get; init; }
    public bool DownsampleInFirstStage { get; init; }
    public bool DownsampleInBottleneck { get; init; }
    public string HiddenAct { get; init; } = "relu";
    public string LayerType { get; init; } = "bottleneck";
    [JsonPropertyName("id2label")] public Dictionary<int, string>? Labels { get; init; }
}

internal sealed partial class ResidualModel(StageContext stage, ResidualConfiguration config)
{
    internal PipelineReply Run()
    {
        stage.Weights.UseFilters(PipelineFamily.Residual);
        if (config.ResidualImage is { } geometry) return RunUnits(geometry);
        // Existing serialized jobs were partitioned by whole groups.
        bool prefixed = stage.Weights.Names.Any(n => n.StartsWith("resnet.", StringComparison.Ordinal));
        var blocks = new ResidualBlocks(stage, prefixed ? "resnet." : "", config.HiddenAct, false);
        Tensor x;
        if (stage.First)
        {
            using var scope = NewDisposeScope();
            var settings = Configuration.ReadOrDefault<ImageSettings>(stage.Model, "preprocessor_config.json");
            int edge = settings.Dimension("shortest_edge", settings.Dimension("width", 224));
            bool crop = settings.DoCenterCrop || settings.CropPct is > 0 and < 1;
            var input = new ImageProcessor(stage, settings with { DoCenterCrop = crop }).Load(edge);
            x = blocks.Stem(input).MoveToOuterDisposeScope();
        }
        else
        {
            using var input = new ActivationStream(stage, false);
            x = input.Read(1)[0];
            input.ExpectEnd();
        }

        for (int i = 0; i < config.Depths.Length; i++)
        {
            if (!stage.Runs(i + 1)) continue;
            x = blocks.Group(x, i, config.Depths[i], config.LayerType == "bottleneck",
                i > 0 || config.DownsampleInFirstStage, config.DownsampleInBottleneck);
        }
        if (!stage.Last)
        {
            using var output = new ActivationStream(stage, true);
            output.Write(x);
            return new(Format: "igpa");
        }
        if (stage.Task == "image-feature-extraction")
            return FeatureMatrixOutput.Write(stage, x.flatten(2).transpose(1, 2));
        var scores = stage.Weights.Linear(x.mean([2, 3]), "classifier.1").softmax(-1);
        return Classification.Top(Neural.Floats(scores), config.Labels);
    }
}
