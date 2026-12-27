using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Fixed dimensions and solver controls for a library export. Prompt tokens
/// are private run inputs. They never become constants in the uploaded program.</summary>
internal sealed record LibraryGeneration(string Task, string Prompt, string? NegativePrompt,
    int Width, int Height, int? Frames, int Steps, double Guidance, int? SequenceLength)
{
    internal object Options()
    {
        if (Task is not ("text-to-video" or "image-to-video" or "text-to-image") ||
            string.IsNullOrWhiteSpace(Prompt) || Prompt.Length > 4096 || NegativePrompt?.Length > 4096 ||
            Width is < 16 or > 2048 || Height is < 16 or > 2048 || Width % 16 != 0 || Height % 16 != 0 ||
            (Task == "text-to-image" ? Frames != null : Frames is not (>= 1 and <= 129)) ||
            (long)Width * Height * (Frames ?? 1) > 16_777_216 || Steps is < 1 or > 16 ||
            !double.IsFinite(Guidance) || Guidance is < 1 or > 30 || Guidance == 1 && !string.IsNullOrEmpty(NegativePrompt) ||
            SequenceLength is < 1 or > 512)
            throw new InvalidDataException("Invalid generation settings.");
        return new
        {
            prompt = Prompt, negative_prompt = NegativePrompt ?? "", width = Width, height = Height, num_frames = Frames,
            num_inference_steps = Steps, guidance_scale = Guidance, max_sequence_length = SequenceLength
        };
    }

    internal IReadOnlyDictionary<string, long[]> Inputs(CheckpointSnapshot source, CaptureManifest manifest)
    {
        var trace = manifest.Capture?.Pipeline;
        if (trace is not { ClassName.Length: > 0 and <= 96, Scheduler.Length: > 0 and <= 96,
                Components.Length: >= 2 and <= 32, Tokens.Count: >= 1 and <= 4, Profile.ValueKind: JsonValueKind.Object } ||
            manifest.Source.ClassName != trace.ClassName || manifest.Source.Task != Task || !source.IsPipeline ||
            !source.Shards.Select(s => s.Component).ToHashSet(StringComparer.Ordinal).SetEquals(trace.Components))
            throw Invalid();
        var profile = trace.Profile;
        if (Number("width") != Width || Number("height") != Height || Number("num_inference_steps") != Steps ||
            Frames != null && Number("num_frames") != Frames ||
            !profile.TryGetProperty("guidance_scale", out var scale) || scale.ValueKind != JsonValueKind.Number ||
            !scale.TryGetDouble(out double value) || value != Guidance)
            throw Invalid();
        int length = Number("max_sequence_length");
        if (length is < 1 or > 512 || SequenceLength.HasValue && length != SequenceLength) throw Invalid();

        var fields = manifest.Inputs.ToDictionary(p => p.Name, StringComparer.Ordinal);
        foreach (var (name, data) in trace.Tokens)
        {
            bool mask = name.EndsWith("attention_mask", StringComparison.Ordinal);
            if (name is not ("input_ids" or "attention_mask" or "negative_input_ids" or "negative_attention_mask") ||
                name.StartsWith("negative_", StringComparison.Ordinal) && Guidance == 1 ||
                data == null || data.Length != length || data.Any(t => t < 0 || t > (mask ? 1 : int.MaxValue)) ||
                !fields.Remove(name, out var port) || port.Dtype != "int64" || !Shape(port, 1, length)) throw Invalid();
        }
        if (!trace.Tokens.ContainsKey("input_ids") ||
            (Guidance > 1) != trace.Tokens.ContainsKey("negative_input_ids") ||
            !fields.Remove("latents", out var noise) || noise.Dtype != "float32" ||
            noise.Shape.Length != (Frames.HasValue ? 5 : 4) || noise.Shape[0].Size != 1) throw Invalid();
        long elements = 1;
        foreach (var axis in noise.Shape)
        {
            if (axis.Size is not (>= 1 and <= 8388608) || (elements *= axis.Size.Value) > 8388608)
                throw Invalid();
        }
        if (Task == "image-to-video" && (!fields.Remove("image", out var image) || image.Dtype != "float32" ||
                !Shape(image, 1, 3, Height, Width))) throw Invalid();
        if (fields.Count != 0 || manifest.Outputs is not [{ Dtype: "float32" } output] ||
            (Frames.HasValue
                ? output.Name != "frames" || !Shape(output, 1, Frames.Value, 3, Height, Width)
                : output.Name != "images" || !Shape(output, 1, 3, Height, Width)))
            throw Invalid();
        return trace.Tokens;

        int Number(string key) => profile.TryGetProperty(key, out var token) && token.ValueKind == JsonValueKind.Number &&
            token.TryGetInt32(out int n) ? n : throw Invalid();
    }

    private static bool Shape(CapturePort port, params long[] expected) => port.Shape.Length == expected.Length &&
        port.Shape.Select(d => d.Size).SequenceEqual(expected.Select(n => (long?)n));

    private static InvalidDataException Invalid() =>
        new("The generation settings do not match the captured inputs and outputs.");
}
