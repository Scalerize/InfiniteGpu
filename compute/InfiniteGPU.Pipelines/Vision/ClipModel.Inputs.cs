using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial class ClipModel
{
    private PipelineNetwork? ValidateRoute(bool video, bool features)
    {
        if (config.Contrastive is not { } model) return null;
        model.Validate();
        var vision = config.VisionConfig;
        var text = config.TextConfig;
        if (model.Video != video || model.Sigmoid != Sigmoid || stage.Task != (features ? model.FeatureTask : model.LabelTask) ||
            model.ImageSize != vision.ImageSize || model.PatchSize != vision.PatchSize || model.Frames != vision.NumFrames ||
            model.ImageSize > stage.Limits.MaxImageSide || (long)model.ImageSize * model.ImageSize > stage.Limits.MaxImagePixels ||
            video && model.Frames > stage.Limits.MaxVideoFrames || !Matches(model.Vision, vision) || !Matches(model.Text, text) ||
            model.Text.Positions != text.MaxPositionEmbeddings ||
            model.Temporal is { } time && (time.Layers != vision.MitNumHiddenLayers || time.Heads != vision.MitNumAttentionHeads ||
                time.PromptLayers != config.PromptLayers || time.PromptHeads != config.PromptNumAttentionHeads))
            throw new InvalidDataException("Incompatible contrastive encoder configuration.");
        int end = stage.Parameters.Partition is { Stages: [.., var final] }
            ? checked(final.First + final.Count) : (features ? model.Bridge + 1 : model.Blocks);
        if (features && end == model.Bridge + 1) model = model with { FeaturesOnly = true };
        if (end != model.Blocks || stage.Start < 0 || stage.Start >= end || stage.End <= stage.Start ||
            stage.Last != stage.Runs(end - 1))
            throw new InvalidDataException("Incomplete contrastive encoder stage.");
        return model.Network();

        static bool Matches(ContrastiveTower shape, ClipTower tower) => shape.Width == tower.HiddenSize &&
            shape.Heads == tower.NumAttentionHeads && shape.Layers == tower.NumHiddenLayers;
    }

    private string[] ReadLabels()
    {
        if (!stage.Parameters.Inputs.TryGetValue("labels", out var labels) ||
            labels.ValueKind != JsonValueKind.Array || labels.GetArrayLength() < 1)
            throw new InvalidDataException("A list of labels is required.");
        return labels.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String
            ? x.GetString()! : throw new InvalidDataException("Expected a text label.")).ToArray();
    }

    private Tensor[] Read(ActivationStream input, bool visual, int labels)
    {
        if (config.Contrastive is not { } model) return input.Read(visual ? 1 : 4);
        if (visual)
        {
            var frame = input.ReadBounded(ActivationLimit.Floats(3, (long)model.Frames * model.Vision.Positions,
                model.Vision.Width));
            if (!frame[0].shape.AsSpan().SequenceEqual([model.Frames, model.Vision.Positions, model.Vision.Width]))
                throw new InvalidDataException("Invalid contrastive visual state.");
            return frame;
        }
        var hidden = labels == 0 ? ActivationLimit.Floats(1, 1, 1) :
            ActivationLimit.Floats(3, (long)labels * model.Text.Positions, model.Text.Width);
        var values = input.ReadBounded([hidden, .. LabelLimits(model, labels)]);
        ValidateLabels(model, values, labels);
        return values;
    }

    private static ActivationLimit[] LabelLimits(ContrastiveGeometry model, int labels)
    {
        var vector = ActivationLimit.Floats(2, 1, model.Projection);
        var placeholder = ActivationLimit.Floats(1, 1, 1);
        var prompts = model.Video ? ActivationLimit.Floats(3, model.Vision.Positions - 1, model.Projection) : placeholder;
        return [vector, prompts, labels == 0 ? placeholder : new ActivationLimit(ScalarType.Int64, 1, labels)];
    }

    private void ValidateLabels(ContrastiveGeometry model, Tensor[] values, int labels)
    {
        if (!values[1].shape.AsSpan().SequenceEqual([1L, model.Projection]) ||
            model.Video && !values[2].shape.AsSpan().SequenceEqual([1L, model.Vision.Positions - 1, model.Projection]))
            throw new InvalidDataException("Invalid contrastive visual projection.");
        if (labels == 0) return;
        var text = values[0];
        if (text.size(0) != labels || text.size(2) != model.Text.Width || text.size(1) > model.Text.Positions ||
            Sigmoid && text.size(1) != model.Text.Positions || values[3].size(0) != labels)
            throw new InvalidDataException("Invalid contrastive label state.");
        long positions = text.size(1);
        foreach (long index in MemoryMarshal.Cast<byte, long>(values[3].bytes))
            if ((ulong)index >= (ulong)positions || Sigmoid && index != positions - 1)
                throw new InvalidDataException("Invalid contrastive label index.");
    }
}
