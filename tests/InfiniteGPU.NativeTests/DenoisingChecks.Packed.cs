using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using System.IO.Compression;
using System.Text.Json;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static async Task PackedIndexAsync(string recording, CancellationToken ct)
    {
        await using var file = File.OpenRead(recording);
        await using var stream = new GZipStream(file, CompressionMode.Decompress);
        var data = (await JsonSerializer.DeserializeAsync<Recording>(stream, cancellationToken: ct))!;
        using var source = new HeaderRepository(data) { PinnedOnly = true };
        using var hub = new HubClient(source);
        var catalog = (await hub.InspectAsync(data.Id, data.Revision, ct)).ForCatalog();
        if (catalog.Network?.Denoising is not { TextLayers: 50, Layers: 50, Blocks: 53,
            Packed: { Transformer: { Width: 5376, Heads: 56 }, Decoder.Layers: 36 } } ||
            catalog.Architecture != DiffusionArchitecture.Packed || !catalog.RequiresComponentRuntime)
            throw new InvalidDataException("A packed directory has the wrong graph.");
        var policy = new HubReadPolicy().ForWorker(catalog.CheckpointHeaders());
        var worker = await hub.InspectAsync(data.Id, data.Revision, ct, policy);
        Console.WriteLine($"PASS offline packed shape reconstruction, {worker.Index!.Length} tensors, " +
            $"{source.Transferred} synthetic metadata bytes including replay.");
        if (File.Exists(recording + ".states.gz"))
            await PackedStateHeadersAsync(data, recording + ".states.gz", ct);
        if (File.Exists(recording + ".adapters.gz"))
            await AdapterHeadersAsync(data, recording + ".adapters.gz", ct);
        if (File.Exists(recording + ".lossless.gz"))
            await PackedStateHeadersAsync(data, recording + ".lossless.gz", ct);
        if (File.Exists(recording + ".pixels.gz"))
            await DirectHeadersAsync(data, recording + ".pixels.gz", ct);
    }

    private static async Task AdapterHeadersAsync(Recording basis, string recording, CancellationToken ct)
    {
        await using var file = File.OpenRead(recording);
        await using var stream = new GZipStream(file, CompressionMode.Decompress);
        var alternatives = (await JsonSerializer.DeserializeAsync<Recording[]>(stream, cancellationToken: ct))!;
        foreach (var alternative in alternatives)
        {
            using var source = new HeaderRepository(basis, alternative) { PinnedOnly = true };
            using var hub = new HubClient(source);
            var part = alternative.Segments.Single();
            using var document = JsonDocument.Parse(part.Data.AsMemory(8));
            var names = document.RootElement.EnumerateObject().Select(x => x.Name).ToArray();
            string mode = names.Any(k => k.EndsWith(".alpha", StringComparison.Ordinal)) ? "alphaOverRank" : "baked";
            var adapter = new PipelineAdapter(basis.Id + "@" + basis.Revision, part.Name, mode, .75);
            var policy = new HubReadPolicy { Adapter = adapter, AutoResolveComponents = false };
            var model = await hub.InspectAsync(alternative.Id, alternative.Revision, ct, policy);
            var catalog = model.ForCatalog();
            var replay = new HubReadPolicy(PinnedComponents: catalog.ComponentPins) { Adapter = catalog.Adapter }
                .ForWorker(catalog.CheckpointHeaders());
            var worker = await hub.InspectAsync(alternative.Id, alternative.Revision, ct, replay);
            int pairs = names.Count(k => k.EndsWith(".weight", StringComparison.Ordinal)) / 2;
            int extra = names.Count(k => k.Contains(".attn.qkv_proj.", StringComparison.Ordinal) &&
                k.EndsWith(".weight", StringComparison.Ordinal));
            var delta = LowRankProjection.Bind(worker.Index!, worker.Adapter);
            if (worker.Adapter != adapter || !worker.RequiresComponentRuntime || delta.Count != pairs + extra ||
                worker.Bytes != catalog.Bytes || !worker.Layout!.Blocks.AsSpan().SequenceEqual(model.Layout!.Blocks))
                throw new InvalidDataException("A packed adapter resolved to an inconsistent stage.");
            var weights = model.Index!.Where(t => t.Name.StartsWith("transformer.adapter.", StringComparison.Ordinal))
                .Select(t => t with { Name = t.Name["transformer.adapter.".Length..] }).ToArray();
            var layout = PackedProjections.Infer(new(part.Name, "", mode), weights);
            if (extra > 0 && (layout.Projections?.Length != pairs ||
                layout.Projections.SelectMany(p => p.Targets).Any(t => !delta.ContainsKey(t))))
                throw new InvalidDataException("Program capture and native projection bindings differ.");
            Console.WriteLine($"PASS offline {alternative.Id}, {pairs} factors, {delta.Count} bindings, " +
                $"{source.Transferred} metadata bytes including worker replay.");
        }
    }

    private static async Task PackedStateHeadersAsync(Recording basis, string recording, CancellationToken ct)
    {
        await using var file = File.OpenRead(recording);
        await using var stream = new GZipStream(file, CompressionMode.Decompress);
        var alternatives = (await JsonSerializer.DeserializeAsync<Recording[]>(stream, cancellationToken: ct))!;
        var policy = new HubReadPolicy { IncludeAlternatives = true, AutoResolveComponents = false };
        var pins = new Dictionary<string, string>(StringComparer.Ordinal) { [basis.Id] = basis.Id + "@" + basis.Revision };
        foreach (var alternative in alternatives)
        {
            using var source = new HeaderRepository(basis, alternative) { PinnedOnly = true };
            using var hub = new HubClient(source);
            bool gguf = alternative.Segments.Single().Name.EndsWith(".gguf", StringComparison.Ordinal);
            int views = 0;
            bool separate = false;
            if (!gguf)
            {
                using var header = JsonDocument.Parse(alternative.Segments.Single().Data.AsMemory(8));
                var names = header.RootElement.EnumerateObject().Select(e => e.Name);
                views = names.Count(k => k.StartsWith(AmaDirectory.Prefix, StringComparison.Ordinal));
                separate = header.RootElement.TryGetProperty("proj_in.weight", out _);
            }
            var inspected = await hub.InspectAsync(alternative.Id, alternative.Revision, ct, ComponentSelection.Apply(policy, pins));
            var catalog = inspected.ForCatalog();
            if (catalog.Network?.Denoising is not { TextLayers: 50, Layers: 50, Blocks: 53,
                Packed: { Transformer: { Width: 5376, Heads: 56, Stacked: var stacked }, Decoder.Layers: 36 } } ||
                stacked == separate ||
                inspected.Index!.Count(t => AmaLayout.IsIndex(t.Name)) != views ||
                catalog.ComponentPins.Count != 1 || catalog.ComponentPins.Any(p => !pins.Contains(p)) ||
                inspected.Index!.Count(t => t.Ggml == GgmlType.Q4_K) != (gguf ? 208 : 0))
                throw new InvalidDataException("A packed projection has the wrong geometry or source.");
            var replay = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(catalog.CheckpointHeaders());
            var worker = await hub.InspectAsync(alternative.Id, alternative.Revision, ct, replay);
            if (worker.Bytes != inspected.Bytes || !worker.Index!.Select(t => (t.Name, t.Ggml, t.Offset, t.Length))
                .SequenceEqual(inspected.Index!.Select(t => (t.Name, t.Ggml, t.Offset, t.Length))))
                throw new InvalidDataException("A replay changed the physical projection ranges.");
            var measured = await hub.MeasureAsync(catalog with { Layout = null }, replay, ct);
            if (!measured.Layout!.Blocks.AsSpan().SequenceEqual(inspected.Layout!.Blocks))
                throw new InvalidDataException("A replay changed packed storage budgets.");
            if (ReferenceEquals(alternative, alternatives[0]))
                await ExplicitComponentsAsync(source, hub, alternative, pins, ct);
            Console.WriteLine($"PASS {alternative.Id}, {worker.Index!.Length} tensors, {views} lossless projections, {source.Transferred} metadata bytes.");
        }
    }

    private static async Task PackedAsync(string reference, CancellationToken ct, string? single = null)
    {
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Packed-");
        try
        {
            if (single != null)
            {
                await SinglePackedAsync(reference, root, single, ct);
                if (Tensor.TotalCount != count) throw new InvalidDataException("Packed streaming leaked a tensor.");
                return;
            }
            if (File.Exists(Path.Combine(reference, "states", "base.safetensors")))
                await PackedSelectionAsync(reference, root, ct);
            using var hub = new HubClient(new RepositoryFixture(Path.Combine(reference, "library")));
            var catalog = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct)).ForCatalog();
            if (!catalog.RequiresComponentRuntime || catalog.Architecture != DiffusionArchitecture.Packed ||
                catalog.Network?.Denoising is not { TextLayers: 50, Layers: 2, Blocks: 53, Packed.Transformer.AudioChannels: 4 } ||
                catalog.Supports("image-to-video") || !catalog.Supports("text-to-video") || catalog.ComponentPins.Count != 0)
                throw new InvalidDataException("Invalid packed component selection.");
            var policy = new HubReadPolicy().ForWorker(catalog.CheckpointHeaders());
            var worker = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy);
            await CheckNativeStagesAsync(hub, catalog, worker, policy, reference,
                root.CreateSubdirectory("packed"), false, ct);
            foreach (string state in new[] { "base", "sampled", "int8", "six", "nvfp4", "nvfp4_header", "gguf", "lossless", "separate", "trellis" })
                if (state == "gguf" ? Directory.Exists(Path.Combine(reference, "gguf")) :
                    File.Exists(Path.Combine(reference, "states", state + ".safetensors")))
                    await SinglePackedAsync(reference, root, state, ct);
            if (Tensor.TotalCount != count) throw new InvalidDataException("Packed streaming leaked a tensor.");
        }
        finally { root.Delete(true); }
    }

    private static async Task SinglePackedAsync(string reference, DirectoryInfo root, string export, CancellationToken ct)
    {
        const string video = "local/video";
        const string revision = "3af9ddb77eda02834413693b40587967a5e1f764";
        bool gguf = export == "gguf";
        using var hub = new HubClient(new RepositoryFixture(
            new(RepositoryFixture.Repository, RepositoryFixture.Revision, Path.Combine(reference, gguf ? "gguf" : "states")),
            new(video, revision, Path.Combine(reference, "library")),
            new("local/wrong", revision, Path.Combine(reference, "library", "transformer"))));
        string id = RepositoryFixture.Repository + "/" + (gguf ? "mixed.gguf" : export + ".safetensors");
        var policy = new HubReadPolicy { IncludeAlternatives = true };
        try
        {
            _ = await hub.InspectAsync(id, RepositoryFixture.Revision, ct, policy);
            throw new InvalidDataException("A video library was silently substituted.");
        }
        catch (ModelLoadException ex) when (ex.Failure == ModelLoadFailure.NeedsBase &&
            ex.Alternatives?.Components is [{ Role: "video_base", Library: "MiniMaxH3ModularPipeline",
                AllowCompatibleSource: true, Candidates: ["MiniMaxAI/MiniMax-H3"] }]) { }
        var pins = new Dictionary<string, string>(StringComparer.Ordinal) { [video] = video + "@" + revision };
        if (export == "base")
        {
            var incompatible = new Dictionary<string, string> { ["local/wrong"] = "local/wrong@" + revision };
            await ExpectFailureAsync(() => hub.InspectAsync(id, RepositoryFixture.Revision, ct,
                ComponentSelection.Apply(policy, incompatible)));
        }
        if (gguf)
            await ExpectFailureAsync(() => hub.InspectAsync(RepositoryFixture.Repository + "/bad.gguf",
                RepositoryFixture.Revision, ct, ComponentSelection.Apply(policy, pins)));
        var catalog = (await hub.InspectAsync(id, RepositoryFixture.Revision, ct, ComponentSelection.Apply(policy, pins)))
            .ForCatalog();
        if (catalog.Network?.Denoising?.Packed?.Transformer is not { } geometry ||
            geometry.Stacked != (export != "separate") ||
            geometry.CurveRows != (export is "base" or "lossless" or "separate" or "trellis" ? 0 : 1025) || catalog.ComponentPins.Count != 1 ||
            catalog.ComponentPins.Any(p => !pins.Contains(p)) || catalog.Repository != id)
            throw new InvalidDataException("Invalid standalone video denoiser.");
        var replay = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(catalog.CheckpointHeaders());
        await ExpectFailureAsync(() => hub.InspectAsync(id, catalog.Revision, ct, replay with { PinnedComponents = null }));
        var worker = await hub.InspectAsync(id, catalog.Revision, ct, replay);
        if (gguf && worker.Index!.Count(t => t.Ggml == GgmlType.Q4_K) != 2)
            throw new InvalidDataException("Packed GGUF projections were expanded or dropped.");
        if (export == "lossless")
            await ExpectFailureAsync(() => hub.InspectAsync(RepositoryFixture.Repository + "/offset.safetensors",
                RepositoryFixture.Revision, ct, ComponentSelection.Apply(policy, pins)));
        await CheckNativeStagesAsync(hub, catalog, worker, replay, export == "base" ? reference : Path.Combine(reference, export),
            root.CreateSubdirectory(export), false, ct);
        if (export is "int8" or "six" or "nvfp4" or "nvfp4_header" or "trellis" or "lossless")
            await CalibratedTileAsync(Path.Combine(root.FullName, export, "text", "all"), ct);
    }

    private static async Task CalibratedTileAsync(string full, CancellationToken ct)
    {
        const string key = "transformer.transformer_blocks.0.attn.qkv_proj";
        var archive = new SafeTensorArchive(full);
        var index = PipelineRunner.ReadProjections(full, archive);
        IMatrixRows Open() => CalibratedRows.Open(archive, key + ".weight", index?.For(key + ".weight")) ??
            throw new InvalidDataException("The selected projection bypassed the tiled decoder.");
        using (var rows = Open())
        {
            var all = new float[rows.Rows * rows.Columns];
            var interval = new float[17 * rows.Columns];
            rows.ReadRows(0, rows.Rows, all, ct);
            rows.ReadRows(121, 17, interval, ct);
            if (!all.AsSpan(121 * rows.Columns, interval.Length).SequenceEqual(interval))
                throw new InvalidDataException("Partial rows crossing a 128-row tile used different calibration.");
        }
        if (archive.Contains(key + ".comfy_quant"))
        {
            var marker = archive.Resolve(key + ".comfy_quant");
            // Only corrupt the temporary synthetic stage, after both worker paths.
            using (var stream = File.Open(marker.File, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                stream.Position = marker.Offset;
                stream.WriteByte(0);
            }
            await ExpectFailureAsync(() =>
            {
                using var rows = Open();
                return Task.CompletedTask;
            });
        }
    }
}
