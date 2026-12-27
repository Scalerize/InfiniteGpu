using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Operators;

/// <summary>A sequence is a single history, never a set of independent examples.
/// A batched forecast keeps channels and horizon separate from the sample axis.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TimeSeriesEvidence(int Version, string Layout, int Context, int Horizon)
{
    internal void Validate(CaptureManifest manifest)
    {
        if (Version != 1 || Horizon is < 1 or > 8192 ||
            manifest is not { Mode: "inference", Source.Kind: "transformers", Relations: null,
                Capture: { Pipeline: null, Processor: null, Generation: null, Guards: not null },
                Inputs: [{ Name: "past_values", Role: "input", Default: false } input],
                Dimensions.Count: 1 } ||
            manifest.Outputs.Any(port => port.Role != "output" || port.Default) ||
            !Matches(input, manifest.Outputs, manifest.Dimensions))
            throw new InvalidDataException("A forecast must preserve the input history, batch and future interval.");
    }

    private bool Matches(CapturePort input, CapturePort[] outputs, Dictionary<string, DimensionRange> axes) =>
        Layout switch
        {
            "sequence" => Context is >= 4 and <= 1024 &&
                input is { Dtype: "float32", Shape: [{ Symbol: "steps" }] } &&
                axes.GetValueOrDefault("steps") is { Min: 1 } steps && steps.Max == Context - 1 &&
                outputs is [
                    { Name: "mean_predictions", Dtype: "float32", Shape: [{ Size: 1 }, { Size: { } average }] },
                    { Name: "full_predictions", Dtype: "float32",
                        Shape: [{ Size: 1 }, { Size: { } length }, { Size: >= 1 and <= 4096 }] }
                ] && average == Horizon && length == Horizon,
            "tensor" => Context is >= 1 and <= 1048576 &&
                input.Dtype is "float32" or "float16" or "bfloat16" or "float64" &&
                input.Shape is [{ Symbol: "batch" }, { Size: { } history }, { Size: { } channels }] &&
                history == Context && channels is >= 1 and <= 4096 &&
                axes.GetValueOrDefault("batch") is { Min: 1, Max: 32 } &&
                outputs is [{ Name: "prediction_outputs",
                    Shape: [{ Symbol: "batch" }, { Size: { } future }, { Size: { } features }] }] &&
                future == Horizon && features == channels && outputs[0].Dtype == input.Dtype,
            _ => false
        };
}
