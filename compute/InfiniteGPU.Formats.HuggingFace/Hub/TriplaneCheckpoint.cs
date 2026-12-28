using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private async Task<JsonElement> TriplaneDescriptionAsync(HubLocation location, PublicRepository manifest,
        WeightSlice[] weights, HubReadPolicy policy, CancellationToken ct)
    {
        if (!weights.Any(w => w.Name == TriplaneConfiguration.Queries) ||
            !weights.Any(w => w.Name == TriplaneConfiguration.Upsampler + ".weight"))
            throw new NotSupportedException(TensorProgram.Missing);
        var candidates = manifest.Files.Where(f => f.Remote is "config.yaml" or "config.yml").ToArray();
        if (candidates.Length != 1) throw new NotSupportedException(TensorProgram.Missing);
        var description = candidates[0];
        if (description.Bytes <= 0 || description.Bytes > policy.MaxMetadataBytes) throw ScalarYaml.Invalid();
        byte[] source = await ReadFileAsync(location.Resolve(manifest.Revision, description.Remote), (int)description.Bytes, ct);
        if (source.Length != description.Bytes) throw ScalarYaml.Invalid();
        var root = ScalarYaml.Read(source, ct);
        if (root["image_tokenizer"] is not JsonObject image ||
            image["pretrained_model_name_or_path"] is not JsonValue id || !id.TryGetValue<string>(out string? repository) ||
            !HubRevision.ValidName(repository) || root.ContainsKey("backbone_config") || root.ContainsKey("components"))
            throw ScalarYaml.Invalid();

        // The image weights belong to this checkpoint. Only its encoder description is external.
        var encoder = ComponentSource.ForConfiguration(policy, repository);
        var config = await ReadFileAsync(encoder.Address, policy.MaxMetadataBytes - source.Length, ct);
        root["backbone_config"] = JsonNode.Parse(config);
        root["components"] = JsonSerializer.SerializeToNode(new[] { encoder });
        return JsonSerializer.SerializeToElement(root);
    }
}
