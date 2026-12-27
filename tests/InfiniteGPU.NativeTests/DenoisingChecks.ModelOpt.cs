using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

internal static partial class DenoisingChecks
{
    private static async Task<string> CreateModelOptAsync(string source, string expected, DirectoryInfo directory,
        CancellationToken ct)
    {
        // Keep the architecture and model parameters identical to the native two-expert
        // run. Only the packaging and the second layer's byte projections change.
        using var hub = new HubClient(new RepositoryFixture(source));
        var model = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct))
            .ForTask("text-to-video", 32);
        var full = directory.CreateSubdirectory("original").FullName;
        await hub.MaterializeAsync(model, new(0, model.Network!.Blocks), new(), full, ct);
        var dense = new SafeTensorArchive(full);
        var bytes = new SafeTensorArchive(Path.Combine(expected, "packed"));
        var result = directory.CreateSubdirectory("diffusers");
        File.Copy(Path.Combine(full, "model_index.json"), Path.Combine(result.FullName, "model_index.json"));
        File.Copy(Path.Combine(full, "scheduler_config.json"),
            Path.Combine(result.CreateSubdirectory("scheduler").FullName, "scheduler_config.json"));
        foreach (var name in new[] { "tokenizer.json", "tokenizer_config.json" })
            File.Copy(Path.Combine(full, name), Path.Combine(result.CreateSubdirectory("tokenizer").FullName, name));
        foreach (var role in new[] { "text_encoder", "transformer", "transformer_2", "vae" })
        {
            string target = result.CreateSubdirectory(role).FullName;
            var config = JsonNode.Parse(File.ReadAllBytes(Path.Combine(full, role + ".config.json")))!.AsObject();
            if (role is "transformer" or "transformer_2")
                config["quantization_config"] = JsonNode.Parse("""
                    {
                        "config_groups": {
                            "group_0": {
                                "input_activations": {"dynamic": false, "num_bits": 8, "type": "float"},
                                "weights": {"dynamic": false, "num_bits": 8, "type": "float"},
                                "targets": ["Linear"]
                            }
                        },
                        "ignore": ["blocks.0*", "condition_embedder*", "patch_embedding", "proj_out"],
                        "quant_algo": "FP8",
                        "quant_method": "modelopt"
                    }
                    """);
            await File.WriteAllTextAsync(Path.Combine(target, "config.json"), config.ToJsonString(), ct);
            string prefix = role + ".";
            var weights = dense.Tensors.Where(t => !bytes.Contains(t.Name)).Concat(bytes.Tensors)
                .Where(t => t.Name.StartsWith(prefix, StringComparison.Ordinal))
                .Select(t => t with { Name = t.Name[prefix.Length..] }).ToArray();
            LocalCheckpoint.Write(target, weights);
        }
        return result.FullName;
    }
}
