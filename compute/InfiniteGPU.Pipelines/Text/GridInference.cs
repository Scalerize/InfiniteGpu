using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>A grid may end at any encoder layer, at the projected rows for a decoder cohort,
/// or in the same process as the complete language decoder.</summary>
internal sealed class GridInference(StageContext stage, GridInference.Config config)
{
    internal sealed record Config(GridPrompt GridPrompt, DecoderConfig TextConfig);

    internal PipelineReply Run()
    {
        var grid = config.GridPrompt;
        var decoder = config.TextConfig;
        decoder.Validate();
        if (stage.Task == "text-generation") return DenseGenerator.Text(stage, decoder, grid.Text);
        if (stage.Start < 0 || stage.Start > grid.Boundary || stage.End <= stage.Start ||
            stage.Last != (stage.End > grid.Boundary) || stage.Last && stage.End != int.MaxValue &&
            stage.End != grid.Boundary + 1)
            throw new InvalidDataException("Invalid grid stage boundaries.");
        if (OptionalImage.Omitted(stage, grid.Boundary, checked(grid.Boundary + 1)))
            return stage.Last ? DenseGenerator.Text(stage, decoder, grid.Text) : new(Format: "igpa");
        bool video = stage.Task == "video-text-to-text";
        using var media = new MediaSequence(grid.TextWidth, grid.Positions);
        media.EncodeVision(stage, new GridPatchEncoder(stage, grid), grid.Boundary, grid.Merge, video);
        if (!stage.Last) return new(Format: "igpa");

        using var scope = NewDisposeScope();
        using var tokenizer = new CheckpointTokenizer(stage.Model, stage.Directory);
        var layout = MediaLayout.ForGrid(grid, video, HybridInference.ReadMarkers(stage.Model));
        layout.Validate(decoder.Shape);
        string text = layout.ResolveText(stage.Parameters.Inputs.TryGetValue("prompt", out var question)
            ? question.GetString() : null);
        var spans = media.Spans();
        var ids = MediaPromptTokens.Encode(tokenizer, layout, text, decoder.VocabSize, spans);
        var coordinates = MediaPromptTokens.Coordinates(spans, grid.Merge);
        var patches = media.Features.Count == 1 ? media.Features[0] : cat(media.Features.ToArray(), 0);
        return DenseGenerator.Generate(stage, decoder, tokenizer, ids, grid.Text, patches, layout.Token, coordinates);
    }
}
