using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Diffusion;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static async Task<string> ParallelSourceAsync(string reference, DirectoryInfo root, CancellationToken ct,
        string folder = "model")
    {
        string shared = await DiffusersBaseAsync(Path.Combine(reference, "ti2v", "source"),
            root.CreateSubdirectory("components"), ct, image: true);
        string source = root.CreateSubdirectory("model").FullName;
        foreach (string name in new[] { "modular_model_index.json", "fastvideo_inference.json",
            "tokenizer/tokenizer.json", "text_encoder/config.json", "text_encoder/model.safetensors",
            "transformer/config.json", "transformer/model.safetensors", "scheduler/scheduler_config.json",
            "vae/config.json", "vae/model.safetensors" })
        {
            string target = Path.Combine(source, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(name.StartsWith("vae/", StringComparison.Ordinal) ?
                shared : Path.Combine(reference, folder), name), target);
        }
        string codec = Path.Combine(source, "vae", "config.json");
        var descriptor = JsonNode.Parse(await File.ReadAllBytesAsync(codec, ct))!;
        descriptor["_class_name"] = "AutoencoderKLWan";
        await File.WriteAllTextAsync(codec, descriptor.ToJsonString(), ct);
        return source;
    }

    private static async Task ParallelAsync(string reference, CancellationToken ct)
    {
        long count = Tensor.TotalCount;
        SparseTiles(reference, ct);
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Parallel-");
        try
        {
            string source = await ParallelSourceAsync(reference, root, ct);
            using var hub = new HubClient(new RepositoryFixture(source));
            var catalog = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct)).ForCatalog();
            if (!catalog.RequiresComponentRuntime || catalog.Architecture != DiffusionArchitecture.Parallel ||
                catalog.Network?.Denoising is not { TextLayers: 2, Layers: 2, Blocks: 10, Parallel.Steps: 32 } ||
                !catalog.Supports("image-to-video") || !catalog.Supports("text-to-video") || catalog.ComponentPins.Count != 0)
                throw new InvalidDataException("Invalid parallel component selection.");
            var policy = new HubReadPolicy().ForWorker(catalog.CheckpointHeaders());
            var worker = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy);
            var results = root.CreateSubdirectory("parallel");
            await CheckNativeStagesAsync(hub, catalog, worker, policy, reference, results, false, ct);
            await CheckNativeStagesAsync(hub, catalog, worker, policy, reference, results, true, ct);
            if (Tensor.TotalCount != count) throw new InvalidDataException("Parallel diffusion leaked a tensor.");

            await Reject("modular_model_index.json", index => index["vae"]![2]!["subfolder"] = "../replacement");
            await Reject("modular_model_index.json", index => index["text_encoder"]![2]!["repo"] = "other/base");
            await Reject("modular_model_index.json", index => index["adapter"] = new JsonArray("custom", "unregistered"));
            await Reject("text_encoder/config.json", config => config["layer_types"]![0] = "unknown");
            await Reject("transformer/config.json", config => config["pdd_steps"] = 31);
            await Reject("fastvideo_inference.json", config => config["pdd_step_indices"]![2] = 4);
            await Reject("fastvideo_inference.json", config => config["vsa_variant"] = "unknown");
            await Reject("fastvideo_inference.json", config => config["vsa_sparsity"] = 2);
            Console.WriteLine("PASS modular declarations, recurrent blocks, prediction schedule and sparsity restrictions.");

            async Task Reject(string name, Action<JsonNode> modify)
            {
                string file = Path.Combine(source, name);
                var bytes = await File.ReadAllBytesAsync(file, ct);
                var json = JsonNode.Parse(bytes)!;
                modify(json);
                await File.WriteAllTextAsync(file, json.ToJsonString(), ct);
                using var changed = new HubClient(new RepositoryFixture(source));
                await ExpectFailureAsync(() => changed.InspectAsync(catalog.Repository, catalog.Revision, ct));
                await File.WriteAllBytesAsync(file, bytes, ct);
            }
        }
        finally { root.Delete(true); }
    }

    private static void SparseTiles(string reference, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        Tensor Input(string name) =>
            tensor(MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(Path.Combine(reference, $"attention.{name}.f32"))
                .AsSpan()).ToArray()).view(1, -1, 16);
        var q = Input("q");
        var k = Input("k");
        var v = Input("v");
        var g = Input("g");
        foreach (var (position, reverse) in new[] { ("first", true), ("last", false) })
        {
            var sparse = new SparseVideoAttention(5, 5, 9, 131, reverse, 0.9);
            var result = sparse.Apply(q, k, v, g, 2, 11, ct);
            float error = (Input(position) - result).abs().max().item<float>();
            if (!(error <= 5e-6f)) throw new InvalidDataException($"Sparse attention parity failed, {error}.");
            Console.WriteLine($"PASS sparse routing, partial {position} tile, two text blocks, max={error:E4}.");
        }
    }
}
