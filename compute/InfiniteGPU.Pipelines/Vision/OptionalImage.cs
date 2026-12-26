using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Carry an omitted image through the same stage boundaries as a real image.
/// Only the first stage receives a local image file. Later stages retain its binding.</summary>
internal static class OptionalImage
{
    internal static bool Omitted(StageContext stage, int boundary, int blocks)
    {
        if (stage.Task != "image-text-to-text" || stage.Start > boundary) return false;
        if (stage.First && File.Exists(Path.Combine(stage.Directory, "input.image"))) return false;
        var image = Array.Find(stage.Parameters.Pipeline.Inputs, f => f.Name == "image");
        if (stage.Parameters.Inputs.ContainsKey("image") || image is not { Kind: "image", Optional: true, Fixed: null })
        {
            if (stage.First && !Legacy(stage))
                throw new InvalidDataException("A bound or required image is missing.");
            return false;
        }

        if (boundary <= 0 || boundary >= blocks || stage.Start < 0 || stage.End <= stage.Start ||
            stage.Parameters.Partition is { } part && (part.Window != null || part.Join != null ||
                (part.Index == 0) != stage.First || part.ValidateStages() != blocks))
            throw new InvalidDataException("Invalid optional image stage.");
        if (stage.Runs(boundary) && string.IsNullOrWhiteSpace(stage.Text("prompt")))
            throw new InvalidDataException("A text prompt is required when the image is omitted.");
        stage.Cancellation.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        if (!stage.First)
        {
            using var source = new ActivationStream(stage, false);
            var zero = ActivationLimit.Integers(1);
            var frame = source.ReadBounded(zero, zero);
            source.ExpectEnd();
            if (frame[0].item<int>() != 0 || frame[1].item<int>() != 0)
                throw new InvalidDataException("Invalid empty image activation.");
        }
        if (stage.End <= boundary)
        {
            using var output = new ActivationStream(stage, true);
            WriteEmpty(output);
        }
        return true;
    }

    // Older gated jobs carried no field descriptions and allowed an omitted image.
    internal static bool Legacy(StageContext stage) => stage.Task == "image-text-to-text" &&
        stage.Parameters.Pipeline.Inputs.Length == 0 && !stage.Parameters.Inputs.ContainsKey("image");

    internal static void WriteEmpty(ActivationStream output)
    {
        using var none = tensor(new int[] { 0 });
        output.Write(none, none);
    }
}
