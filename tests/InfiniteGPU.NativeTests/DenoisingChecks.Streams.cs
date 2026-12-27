using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static async Task StreamsAsync(string reference, CancellationToken ct)
    {
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-VideoStreams-");
        try
        {
            foreach (string layout in new[] { "paired", "causal" })
            {
                bool paired = layout == "paired";
                var dir = root.CreateSubdirectory(layout);
                string source = Path.Combine(reference, layout);
                string components = Path.Combine(reference, paired ? "ti2v" : "t2v", "source");
                if (!paired) components = await DiffusersBaseAsync(components, dir, ct);
                const string id = "local/components";
                const string revision = "9caf3e125b2bcd84728a6bd6da8a2ddf480a75ef";
                string[] selectors = paired ? [id] : [id + "/text_encoder", id + "/tokenizer", id + "/vae", id + "/scheduler"];
                var pins = selectors.ToDictionary(s => s, _ => id + "@" + revision, StringComparer.Ordinal);
                string adapters = Path.Combine(source, "adapters");
                if (Directory.Exists(adapters))
                {
                    const string adapter = "local/adapter";
                    using var adapted = new HubClient(new StreamSource(Path.Combine(source, "library"),
                        new(id, revision, components), new RepositoryFixture.Snapshot(adapter, VideoRevision, adapters)));
                    var selection = new PipelineAdapter(RepositoryFixture.Repository + "@" + RepositoryFixture.Revision,
                        "video.safetensors", "alphaOverRank", .75, 4);
                    var bound = await VideoBindingAsync(adapted, adapter, VideoRevision, selection,
                        DiffusionArchitecture.Wan, paired ? 6 : 4, ct, dependencies: pins);
                    await CheckNativeStagesAsync(adapted, bound.Catalog, bound.Worker, bound.Replay, source, dir, false, ct);
                    if (Tensor.TotalCount != count) throw new InvalidDataException("A video stream adapter leaked a tensor.");
                    continue;
                }
                using var hub = new HubClient(new StreamSource(source, new(id, revision, components)));
                var inspected = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct,
                    new(PinnedComponents: pins));
                var catalog = inspected.ForCatalog();
                if (catalog.Network?.Denoising is not { TextLayers: 2, Layers: 2, Streams: { } streams } ||
                    streams.Paired != paired || streams.Causal == paired || !catalog.RequiresComponentRuntime ||
                    catalog.Supports("image-to-video") || !catalog.Supports("text-to-video") ||
                    !Matches(catalog.ComponentPins))
                    throw new InvalidDataException("Incorrect latent stream selection.");
                var policy = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(catalog.CheckpointHeaders());
                var worker = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy);
                if (!Matches(worker.ComponentPins))
                    throw new InvalidDataException("A video stream lost its source revision.");
                await CheckNativeStagesAsync(hub, catalog, worker, policy, source, dir, false, ct);
                if (Tensor.TotalCount != count) throw new InvalidDataException("Video streams leaked a tensor.");
                if (!paired)
                    await RejectCausalProgramsAsync(source, dir, new(id, revision, components), policy, ct);

                bool Matches(IReadOnlyDictionary<string, string> actual) => actual.Count == pins.Count &&
                    pins.All(x => actual.TryGetValue(x.Key, out string? selected) && x.Value == selected);
            }
        }
        finally { root.Delete(true); }
    }

    private static async Task RejectCausalProgramsAsync(string source, DirectoryInfo parent,
        RepositoryFixture.Snapshot components, HubReadPolicy replay, CancellationToken ct)
    {
        string input = parent.CreateSubdirectory("causal-input").FullName;
        const string index = "modular_model_index.json";
        foreach (var file in new[] { "transformer/config.json", "transformer/diffusion_pytorch_model.safetensors" })
        {
            string target = Path.Combine(input, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(source, file), target);
        }
        byte[] manifest = await File.ReadAllBytesAsync(Path.Combine(source, index), ct);
        await Reject(m => m["transformer"]![2]!["repo"] = components.Repository);
        await Reject(m => m["text_encoder"]![2]!["revision"] = "main");
        await Reject(m => m["tokenizer"]![2]!["trust_remote_code"] = true);
        await Reject(m => m["replacement"] = new JsonArray("custom", "unregistered"));
        await File.WriteAllBytesAsync(Path.Combine(input, "model_index.json"), manifest, ct);
        await Reject(m => { m["num_frames_per_block"] = 2; m["kv_cache_num_frames"] = 2; });
        Console.WriteLine("PASS scoped causal roles, save locations, immutable revisions and matching mirrors.");

        async Task Reject(Action<JsonObject> change)
        {
            var json = JsonNode.Parse(manifest)!.AsObject();
            change(json);
            await File.WriteAllTextAsync(Path.Combine(input, index), json.ToJsonString(), ct);
            using var hub = new HubClient(new StreamSource(input, components));
            await ExpectFailureAsync(() => hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision,
                ct, replay));
        }
    }

    private sealed class StreamSource(string directory, RepositoryFixture.Snapshot components,
        params RepositoryFixture.Snapshot[] additional) : DelegatingHandler(new RepositoryFixture(
            new(RepositoryFixture.Repository, RepositoryFixture.Revision, directory), [components, .. additional]))
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/" + components.Repository + "/resolve/", StringComparison.Ordinal) &&
                path.Contains("diffusion_pytorch_model-", StringComparison.Ordinal))
                throw new InvalidOperationException("The selected denoiser was replaced by the dense base.");
            var response = await base.SendAsync(request, ct);
            if (!path.StartsWith("/api/models/" + RepositoryFixture.Repository + "/", StringComparison.Ordinal))
                return response;
            using var original = response.Content;
            var json = JsonNode.Parse(await original.ReadAsByteArrayAsync(ct))!.AsObject();
            foreach (var item in json["siblings"]!.AsArray())
            {
                if (item!["rfilename"]!.GetValue<string>() != "weights/inference.safetensors") continue;
                using var data = File.OpenRead(Path.Combine(directory, "weights", "inference.safetensors"));
                string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(data, ct));
                item["lfs"] = new JsonObject { ["sha256"] = digest };
            }
            response.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(json));
            return response;
        }
    }

    private static async Task<string> DiffusersBaseAsync(string source, DirectoryInfo directory, CancellationToken ct,
        bool image = false)
    {
        using var hub = new HubClient(new RepositoryFixture(source));
        var model = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct))
            .ForTask(image ? "image-to-video" : "text-to-video", 32);
        var full = directory.CreateSubdirectory("original").FullName;
        await hub.MaterializeAsync(model, new(0, model.Network!.Blocks), new(), full, ct);
        var dense = new SafeTensorArchive(full);
        var result = directory.CreateSubdirectory("base");
        File.Copy(Path.Combine(full, "scheduler_config.json"),
            Path.Combine(result.CreateSubdirectory("scheduler").FullName, "scheduler_config.json"));
        File.Copy(Path.Combine(full, "tokenizer.json"),
            Path.Combine(result.CreateSubdirectory("tokenizer").FullName, "tokenizer.json"));
        foreach (var role in new[] { "text_encoder", "vae" })
        {
            string target = result.CreateSubdirectory(role).FullName;
            File.Copy(Path.Combine(full, role + ".config.json"), Path.Combine(target, "config.json"));
            string prefix = role + ".";
            LocalCheckpoint.Write(target, dense.Tensors.Where(t => t.Name.StartsWith(prefix, StringComparison.Ordinal))
                .Select(t => t with { Name = t.Name[prefix.Length..] }).ToArray());
        }
        return result.FullName;
    }
}
