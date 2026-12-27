using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using System.Text.Json;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private const string VideoBasis = "local/video";
    private const string VideoRevision = "3af9ddb77eda02834413693b40587967a5e1f764";
    private const string VideoSelection = VideoBasis + "@" + VideoRevision;

    private static void AdapterContract()
    {
        var request = new PipelineAdapter(VideoSelection, "choices/a.safetensors", "baked", .75);
        var folder = request with { Basis = VideoBasis + "/library@" + VideoRevision.ToUpperInvariant() };
        if (!request.IsValid() || folder.Pin().Key != VideoBasis + "/library" || folder.Pin().Value != VideoSelection ||
            request != JsonSerializer.Deserialize<PipelineAdapter>(JsonSerializer.Serialize(request)))
            throw new InvalidDataException("A valid adapter did not round-trip.");
        var checkpoint = folder with { Version = 2, BasisFile = "merged.amaf.safetensors" };
        var variant = checkpoint with { BasisFile = "quantized.gguf" };
        if (!checkpoint.IsValid() || !variant.IsValid() || !checkpoint.Pin().Equals(folder.Pin()) ||
            checkpoint != JsonSerializer.Deserialize<PipelineAdapter>(JsonSerializer.Serialize(checkpoint)) ||
            ComponentSelection.Key(null, checkpoint) == ComponentSelection.Key(null, variant) ||
            ComponentSelection.Key(null, checkpoint) == ComponentSelection.Key(null, folder) ||
            (variant with { Basis = VideoBasis + "/library" }).AtRevision(VideoSelection) !=
                (variant with { Basis = VideoBasis + "/library@" + VideoRevision }))
            throw new InvalidDataException("A versioned adapter lost its checkpoint or immutable revision.");
        foreach (var invalid in new[]
        {
            request with { Basis = VideoBasis }, request with { Basis = VideoBasis + "@main" },
            request with { Basis = "host:42/video@" + VideoRevision }, request with { Basis = VideoBasis + "/../folder@" + VideoRevision },
            request with { File = "/bad.safetensors" }, request with { File = "x/../bad.safetensors" },
            request with { File = "nested//bad.safetensors" }, request with { File = "bad.pt" },
            request with { Scale = double.NaN }, request with { Scale = double.NegativeInfinity },
            request with { Scale = 3.5e38 }, request with { Alpha = .25 },
            request with { Scaling = "alphaOverRank", Alpha = -1 }, request with { Scaling = "alphaOverRank", Alpha = double.NaN },
            request with { Scaling = "unknown" }, request with { Version = 2 }, request with { Version = 3 },
            request with { BasisFile = "other.gguf" }, request with { File = "shard-00001-of-00002.safetensors" },
            variant with { BasisFile = "../other.gguf" }, variant with { BasisFile = "folder/a.gguf" },
            variant with { BasisFile = "a.bin" }, variant with { BasisFile = ".safetensors" },
            variant with { BasisFile = "shard-00001-of-00002.safetensors" },
            variant with { BasisFile = "https://example.com/a.gguf" }
        })
            if (invalid.IsValid()) throw new InvalidDataException("Unsafe adapter settings were accepted.");
        try
        {
            _ = JsonSerializer.Deserialize<PipelineAdapter>("{}");
            throw new InvalidDataException("An omitted coefficient was accepted.");
        }
        catch (JsonException) { }
    }

    private static PipelineAdapter PackedChoice(string style) =>
        new(VideoSelection, style + ".safetensors", style == "baked" ? "baked" : "alphaOverRank",
            style == "direct" ? -.625 : .875, style is "global" or "direct" ? 4.5 : null);

    private static async Task AdaptersAsync(string reference, CancellationToken ct)
    {
        AdapterContract();
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Adapters-");
        try
        {
            using var hub = new HubClient(new RepositoryFixture(
                new(RepositoryFixture.Repository, RepositoryFixture.Revision, Path.Combine(reference, "adapters")),
                new(VideoBasis, VideoRevision, Path.Combine(reference, "library")),
                new("local/wrong", VideoRevision, Path.Combine(reference, "library", "transformer"))));
            foreach (string style in new[] { "baked", "global", "layer", "direct" })
            {
                var choice = PackedChoice(style);
                string id = RepositoryFixture.Repository + (style == "global" ? "/" + choice.File : "");
                var policy = new HubReadPolicy { Adapter = choice, AutoResolveComponents = false };
                var inspected = await hub.InspectAsync(id, RepositoryFixture.Revision, ct, policy);
                var catalog = inspected.ForCatalog();
                if (catalog.ComponentPins.Count != 1 || catalog.ComponentPins[VideoBasis] != VideoSelection ||
                    catalog.Network?.Denoising is not { Packed: not null, AdapterWorkspace: > 0 } ||
                    catalog.Adapter != choice || catalog.Repository != id || !catalog.RequiresComponentRuntime ||
                    catalog.Files.Count(f => f.Component == null && !f.Embedded) != 1)
                    throw new InvalidDataException("The selected adapter or its immutable source was lost.");
                var replay = new HubReadPolicy(PinnedComponents: catalog.ComponentPins) { Adapter = catalog.Adapter }
                    .ForWorker(catalog.CheckpointHeaders());
                var worker = await hub.InspectAsync(id, catalog.Revision, ct, replay);
                if (worker.Bytes != catalog.Bytes || worker.Adapter != choice ||
                    !worker.Index!.Select(t => t.Name).SequenceEqual(inspected.Index!.Select(t => t.Name)))
                    throw new InvalidDataException("An adapter replay differs from the original directory.");
                if (style == "baked") await RejectAdapterAsync(hub, policy, replay, ct);
                var expected = Path.Combine(reference, style);
                var directory = root.CreateSubdirectory(style);
                await CheckNativeStagesAsync(hub, catalog, worker, replay, expected, directory, false, ct);
                if (style == "layer")
                    await CheckAlphaAsync(hub, policy, root.CreateSubdirectory("invalid"), ct);
                Console.WriteLine($"PASS low-rank {style} direct, streamed and isolated worker stages.");
            }
            if (Tensor.TotalCount != count) throw new InvalidDataException("A low-rank projection leaked a tensor.");
        }
        finally { root.Delete(true); }
    }

    private static async Task RejectAdapterAsync(HubClient hub, HubReadPolicy policy, HubReadPolicy replay, CancellationToken ct)
    {
        const string id = RepositoryFixture.Repository;
        var request = policy.Adapter!;
        Task Inspect(HubReadPolicy settings) => hub.InspectAsync(id, RepositoryFixture.Revision, ct, settings);
        foreach (string name in new[] { "rows", "width", "rank", "alias", "other", "absent", "layer" })
            await ExpectFailureAsync(() => Inspect(policy with { Adapter = request with { File = name + ".safetensors" } }));
        await ExpectFailureAsync(() => Inspect(policy with { Adapter = request with { Scaling = "alphaOverRank" } }));
        await ExpectFailureAsync(() => Inspect(policy with { Adapter = request with { Basis = "local/wrong@" + VideoRevision } }));
        await ExpectFailureAsync(() => Inspect(policy with { MaxHeaderBytes = 32 }));
        await ExpectFailureAsync(() => Inspect(policy with { MaxMetadataBytes = 1024 }));
        await ExpectFailureAsync(() => Inspect(replay with { PinnedComponents = null }));
        await ExpectFailureAsync(() => hub.InspectAsync(id + "/layer.safetensors", RepositoryFixture.Revision, ct, policy));
        foreach (var (component, pin) in new[] { (VideoBasis, VideoBasis + "@" + RepositoryFixture.Revision),
            ("local/extra", "local/extra@" + VideoRevision) })
        {
            try
            {
                await Inspect(replay with { PinnedComponents = new Dictionary<string, string> { [component] = pin } });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException) { continue; }
            throw new InvalidDataException("An unused or replaced adapter pin was ignored.");
        }
    }

    private static async Task CheckAlphaAsync(HubClient hub, HubReadPolicy policy, DirectoryInfo destination, CancellationToken ct)
    {
        var request = policy.Adapter! with { File = "nan.safetensors" };
        policy = policy with { Adapter = request };
        // Scalar payloads remain inaccessible during directory inspection. They
        // are checked after staging, before the first denoising step.
        var catalog = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct, policy);
        int block = catalog.Network!.Denoising!.Denoise;
        await hub.MaterializeAsync(catalog, new(block, 1), policy with { PinnedComponents = catalog.ComponentPins },
            destination.FullName, ct);
        using var weights = new ModelWeights(new SafeTensorArchive(destination.FullName), ct);
        using var transformer = weights.Component("transformer");
        await ExpectFailureAsync(() =>
        {
            transformer.BindAdapter(request, 3);
            return Task.CompletedTask;
        });
    }
}
