using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static class SpectrogramChecks
{
    internal static void Verify(string folder, PipelineNetwork model, IReadOnlyCollection<WeightSlice> tensors)
    {
        const string suffix = "embeddings.patch_embeddings.projection.weight";
        var stem = tensors.Single(t => t.Name.EndsWith(suffix, StringComparison.Ordinal)).Name[..^suffix.Length];
        var renamed = tensors.Select(t => t.Name.StartsWith(stem, StringComparison.Ordinal) &&
            !t.Name.StartsWith("classifier.", StringComparison.Ordinal) ? t with { Name = "renamed." + t.Name[stem.Length..] } : t).ToArray();
        var config = JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder, "config.json")))!.AsObject();
        config["model_type"] = "unrelated-description-name";
        var search = JsonSerializer.SerializeToElement(config);
        var binding = TensorSchema.Bind(search, renamed);
        using var description = JsonDocument.Parse(binding.ResolvedConfig!);
        if (binding.Network.Spectrogram != model.Spectrogram || binding.Network.Positions != model.Positions ||
            description.RootElement.GetProperty("spectrogram_prefix").GetString() != "renamed.")
            throw new InvalidDataException("A spectrogram prefix changed the selected operator graph.");
        var plain = TensorSchema.Bind(search, renamed.Where(t => !t.Name.StartsWith("classifier.", StringComparison.Ordinal)).ToArray());
        if (!plain.Program.Supports("audio-feature-extraction") || plain.Program.Supports("audio-classification"))
            throw new InvalidDataException("The selected classifier does not match the output weights.");
        foreach (string key in new[] { "renamed.embeddings.position_embeddings", "renamed.encoder.layer.0.attention.attention.key.weight" })
        {
            var broken = renamed.Select(t => t.Name == key ? t with { Dimensions = [1L] } : t).ToArray();
            try { TensorSchema.Bind(search, broken); }
            catch (NotSupportedException) { continue; }
            throw new InvalidDataException("An invalid patch grid or projection reached a worker.");
        }
        var shape = model.Spectrogram!;
        long narrow = shape.Workspace(model, 1)[1];
        long broad = shape.Workspace(model, model.Positions)[1];
        if (model.Positions > 1 && narrow >= broad)
            throw new InvalidDataException("Attention memory did not follow the query tile.");
        Console.WriteLine($"PASS renamed acoustic patch stack, optional classifier and early rejection, layer tile 1/full {narrow}/{broad} B.");
    }
}
