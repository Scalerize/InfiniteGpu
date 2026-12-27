using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static async Task<(PipelineBundle Catalog, PipelineBundle Worker, HubReadPolicy Replay)> VideoBindingAsync(
        HubClient hub, string id, string revision, PipelineAdapter choice, string architecture,
        int count, CancellationToken ct, int other = 0, Dictionary<string, string>? dependencies = null)
    {
        var (key, value) = choice.Pin();
        var expected = new Dictionary<string, string>(dependencies ?? new(), StringComparer.Ordinal) { [key] = value };
        bool SamePins(PipelineBundle bundle) => bundle.ComponentPins.Count == expected.Count &&
            bundle.ComponentPins.All(pin => expected.Contains(pin));
        var policy = new HubReadPolicy { Adapter = choice, AutoResolveComponents = false };
        if (dependencies != null)
        {
            var partial = new Dictionary<string, string>(dependencies, StringComparer.Ordinal);
            partial.Remove(partial.Keys.First());
            var request = ComponentSelection.Apply(policy with { IncludeAlternatives = true }, partial);
            try
            {
                _ = await hub.InspectAsync(id, revision, ct, request);
                throw new InvalidDataException("An adapter silently resolved missing components.");
            }
            catch (ModelLoadException ex) when (ex.Failure == ModelLoadFailure.NeedsBase &&
                ex.Alternatives is { Components: { } roles, ComponentPins: { } pins } alternatives)
            {
                if (alternatives.Repository != id || alternatives.Revision != revision ||
                    roles.Single(r => r.Role == "adapter_basis").Candidates.Single() != key ||
                    !pins.TryGetValue(key, out string? chosen) || chosen != value || !partial.All(pair => pins.Contains(pair)) ||
                    pins.Keys.Any(name => !roles.Any(role => role.Candidates.Contains(name, StringComparer.Ordinal))))
                    throw new InvalidDataException("A nested component retry lost its model, role or revision.");
            }
            policy = ComponentSelection.Apply(policy, dependencies);
        }
        var catalog = (await hub.InspectAsync(id, revision, ct, policy)).ForCatalog();
        if (!SamePins(catalog) ||
            catalog.Network?.Denoising is not { AdapterWorkspace: > 0 } ||
            catalog.Adapter != choice || catalog.Architecture != architecture ||
            catalog.Repository != id || !catalog.RequiresComponentRuntime)
            throw new InvalidDataException("A video adapter lost its explicit source or scaling.");
        var replay = new HubReadPolicy(PinnedComponents: catalog.ComponentPins) { Adapter = choice }
            .ForWorker(catalog.CheckpointHeaders());
        var worker = await hub.InspectAsync(id, catalog.Revision, ct, replay);
        if (worker.Bytes != catalog.Bytes || worker.Adapter != choice ||
            !SamePins(worker) || worker.CacheKey != catalog.CacheKey ||
            LowRankProjection.Bind(worker.Index!, choice).Count != count ||
            LowRankProjection.Bind(worker.Index!, choice, role: "transformer_2").Count != other)
            throw new InvalidDataException("The selected video adapter was not reproduced on a worker.");
        if (dependencies != null)
        {
            foreach (string pin in expected.Keys)
            {
                var incomplete = new Dictionary<string, string>(expected);
                incomplete.Remove(pin);
                await ExpectFailureAsync(() => hub.InspectAsync(id, revision, ct, replay with { PinnedComponents = incomplete }));
            }
            foreach (var (pin, original) in dependencies)
            {
                var changed = new Dictionary<string, string>(expected) { [pin] = original[..^40] + revision };
                await ExpectFailureAsync(() => hub.InspectAsync(id, revision, ct, replay with { PinnedComponents = changed }));
            }
        }
        return (catalog, worker, replay);
    }

    private static async Task VideoAdaptersAsync(string reference, CancellationToken ct)
    {
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-VideoAdapter-");
        try
        {
            foreach (var (name, architecture, first, second) in new[]
            {
                ("native", DiffusionArchitecture.Wan, 5, 0), ("dual", DiffusionArchitecture.Wan, 1, 2),
                ("joint", DiffusionArchitecture.CogVideo, 3, 0),
                ("dual-stream", DiffusionArchitecture.Hunyuan, 16, 0),
                ("glyph", DiffusionArchitecture.GlyphVideo, 12, 0),
                ("parallel", DiffusionArchitecture.Parallel, 5, 0),
                ("audiovisual", DiffusionArchitecture.Sana, 6, 0),
                ("native-glyph", DiffusionArchitecture.GlyphVideo, 6, 0),
                ("native-legacy", DiffusionArchitecture.Hunyuan, 16, 0)
            })
            {
                string expected = Path.Combine(reference, name);
                if ((name is "glyph" or "parallel" or "audiovisual" or "native-glyph" or "native-legacy") &&
                    !Directory.Exists(expected)) continue;
                string library = name == "parallel"
                    ? await ParallelSourceAsync(expected, root.CreateSubdirectory("parallel-inputs"), ct, "library")
                    : Path.Combine(expected, "library");
                Dictionary<string, string>? dependencies = null;
                RepositoryFixture.Snapshot[] sources = [];
                if (name == "audiovisual") (dependencies, sources) = AudioVideoSources(expected);
                if (name is "native-glyph" or "native-legacy")
                    (dependencies, sources) = DualStreamSources(expected, name == "native-glyph");
                HubClient Open(string folder) => new(new RepositoryFixture(
                    new(RepositoryFixture.Repository, RepositoryFixture.Revision, folder),
                    [new(VideoBasis, VideoRevision, library), .. sources]));
                string adapters = Path.Combine(expected, "adapters");
                using var hub = Open(adapters);
                string source = name == "joint" ? VideoBasis + "/nested@" + VideoRevision : VideoSelection;
                var choice = new PipelineAdapter(source, "video.safetensors", "alphaOverRank", .75, 4);
                const string id = RepositoryFixture.Repository, revision = RepositoryFixture.Revision;
                var pair = await VideoBindingAsync(hub, id, revision, choice, architecture, first, ct, second, dependencies);
                var output = root.CreateSubdirectory(name);
                await CheckNativeStagesAsync(hub, pair.Catalog, pair.Worker, pair.Replay, expected, output, false, ct);
                if (name is "native" or "parallel")
                    await CheckNativeStagesAsync(hub, pair.Catalog, pair.Worker, pair.Replay, expected, output, true, ct);
                if (name is "dual-stream" or "glyph" or "native-glyph" or "native-legacy")
                {
                    using var flat = Open(FlatAdapter(adapters, choice.File, root.CreateSubdirectory(name + "-names")));
                    var alias = await VideoBindingAsync(flat, id, revision, choice, architecture, first, ct, second, dependencies);
                    await CheckNativeStagesAsync(flat, alias.Catalog, alias.Worker, alias.Replay, expected,
                        root.CreateSubdirectory(name + "-flat"), false, ct);
                }
                if (name == "joint")
                {
                    await WrongTargetAsync("collision");
                    await WrongTargetAsync("inactive");
                }
                if (name == "dual") await WrongTargetAsync("ambiguous");
                if (name == "glyph")
                {
                    await WrongTargetAsync("lookup");
                    await WrongTargetAsync("masked");
                }
                if (Tensor.TotalCount != count) throw new InvalidDataException("A video adapter leaked a tensor.");

                Task WrongTargetAsync(string code) => ExpectFailureAsync(() => hub.InspectAsync(id, revision, ct,
                    new HubReadPolicy { Adapter = choice with { File = code + ".safetensors" } }));
            }
        }
        finally { root.Delete(true); }
    }
}
