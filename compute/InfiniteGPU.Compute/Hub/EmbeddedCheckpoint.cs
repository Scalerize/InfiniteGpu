using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private async Task<PipelineBundle> InspectEmbeddedAsync(string repository, HubLocation location,
        PublicRepository manifest, HubReadPolicy policy, CancellationToken ct)
    {
        var roots = manifest.Files.Where(f => !f.Remote.Contains('/') && IsRepositoryPath(f.Remote) &&
            (location.Checkpoint == null || f.Remote == location.Checkpoint)).ToArray();
        var archives = roots.Where(f => f.Remote.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (archives.Length == 0)
        {
            if (await InspectEmbeddedStateAsync(repository, location, manifest, policy, ct) is { } model) return model;
            if (location.Checkpoint != null) throw new NotSupportedException("The selected checkpoint was not found.");
            var folder = manifest.Files.FirstOrDefault(f => IsRepositoryPath(f.Remote) &&
                f.Remote.EndsWith("/config.json", StringComparison.Ordinal));
            if (folder != null && !manifest.Files.Any(f => !f.Remote.Contains('/') && IsWeight(f)))
                throw new NotSupportedException("Choose a model folder, for example " +
                    repository + "/" + folder.Remote[..^"/config.json".Length] + ".");
            throw new NotSupportedException(TensorProgram.Missing);
        }

        // If a repository offers several training checkpoints, select only an unambiguous single-step export.
        var candidates = archives.Length == 1 ? archives : archives.Where(f =>
            f.Remote.EndsWith("_1step.ckpt", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length != 1)
            throw new NotSupportedException("Choose a checkpoint by adding its file name after the repository name.");
        var file = candidates[0] with { Name = "pytorch_model.bin" };
        var address = location.Resolve(manifest.Revision, file.Remote);
        int budget = CheckpointHeaders.Remaining(policy.CheckpointHeaders, [file.Remote]);
        var (index, header) = await TorchIndexAsync(address, file, policy, HeaderReaders, budget, ct);
        if (header != null) file = file with { CheckpointHeader = header };
        var metadata = index.Description ?? await TriplaneDescriptionAsync(location, manifest, index.Weights, policy, ct);

        var files = new List<PipelineFile> { file };
        var bundle = new PipelineBundle(repository, manifest.Revision, manifest.Tag, "", manifest.License, files);
        var tensors = index.Weights;
        JsonElement config = metadata.TryGetProperty("config", out var embedded) ? embedded : metadata;
        if (SpatialGeneration.Components(metadata, tensors) is { } components)
        {
            var image = ComponentSource.For(policy, components.Vision);
            var volume = ComponentSource.For(policy, components.Volume);
            var references = new[] { image, volume };
            var extensions = await Task.WhenAll(references.Select(async (source, i) =>
            {
                var origin = await ReadRepositoryAsync(source.Repository, source.Revision, policy, ct);
                var part = origin.Files.SingleOrDefault(f => f.Remote == source.File)
                    ?? throw new NotSupportedException(TensorProgram.Incomplete);
                return part with
                {
                    Name = FormattableString.Invariant($"model-{i + 1:00000}-of-{references.Length:00000}.safetensors"),
                    Component = source, TensorPrefix = i == 0 ? SpatialGeneration.Backbone : LiToConfiguration.Volume
                };
            }));
            var external = await ReadHeadersAsync(bundle with { Files = extensions }, policy, ct);
            var backbone = await ReadFileAsync(HubLocation.Parse(image.Repository).Resolve(image.Revision, "config.json"),
                policy.MaxMetadataBytes, ct);
            var composite = new JsonObject
            {
                ["hyper_parameters"] = JsonNode.Parse(metadata.GetProperty("hyper_parameters").GetRawText()),
                ["backbone_config"] = JsonNode.Parse(backbone),
                // Include source revisions in the normalized configuration and consequently the cache key.
                ["components"] = JsonSerializer.SerializeToNode(references)
            };
            config = JsonSerializer.SerializeToElement(composite);
            files.AddRange(extensions);
            tensors = [.. tensors, .. external];
        }

        if (config.ValueKind != JsonValueKind.Object || !config.EnumerateObject().Any())
            throw new NotSupportedException(TensorProgram.Missing);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config);
        files.Add(new("config.json", "config.json", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)))
        {
            Content = bytes
        });
        ValidateFiles(files, policy);
        return await DescribeAsync(bundle, config, policy, ct, tensors);
    }
}
