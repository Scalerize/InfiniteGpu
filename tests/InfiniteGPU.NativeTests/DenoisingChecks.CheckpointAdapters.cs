using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    // --checkpoint-adapters consumes synthetic sources only. WAN_CHECKPOINT_ADAPTERS,
    // PACKED_CHECKPOINT_ADAPTERS and LTX_CHECKPOINT_ADAPTERS enable dense PyTorch oracles.
    // Two arguments also exercise a previously generated, standalone adapter with
    // the same seed as the joined, uncompressed checkpoint.
    private static async Task CheckpointAdaptersAsync(string reference, string? existing, CancellationToken ct)
    {
        AdapterContract();
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-CheckpointAdapter-");
        try
        {
            if (existing != null)
            {
                await MixedExportsAsync(reference, existing, root, ct);
                foreach (string style in new[] { "direct", "baked" })
                {
                    await AdaptPackedAsync(reference, "base", existing, style, root, ct);
                    await AdaptPackedAsync(reference, "base", existing, style, root, ct, flat: true);
                }
            }
            else if (Directory.Exists(Path.Combine(reference, "composed")))
            {
                await AdaptAudioVideoAsync(reference, "dev", "ltx-2.3-22b-dev", root, ct);
                await AdaptAudioVideoAsync(reference, "distilled", "arbitrary", root, ct);
                await AdaptAudioVideoAsync(reference, "fp8", "small_fp8mixed", root, ct);
            }
            else if (Directory.Exists(Path.Combine(reference, "dual-gguf")))
            {
                foreach (string mode in new[] { "gguf", "dual-gguf" })
                    await AdaptExpertsAsync(Path.Combine(reference, mode), root.CreateSubdirectory(mode),
                        mode == "dual-gguf", ct);
            }
            else
            {
                int tested = 0;
                foreach (string export in new[] { "sampled", "int8", "six", "nvfp4", "nvfp4_header", "gguf",
                    "lossless", "separate", "trellis" })
                {
                    string scenario = Path.Combine(reference, export);
                    string adapters = Path.Combine(scenario, "adapters");
                    if (!Directory.Exists(adapters)) continue;
                    string path = Directory.GetFiles(adapters, "*.safetensors").Single();
                    string style = Path.GetFileNameWithoutExtension(path);
                    await AdaptPackedAsync(reference, export, scenario, style, root, ct);
                    if (export == "separate") await AdaptPackedAsync(reference, export, scenario, style, root, ct, flat: true);
                    tested++;
                }
                if (tested == 0) throw new InvalidDataException("Generate compressed adapter fixtures first.");
            }
            if (Tensor.TotalCount != count) throw new InvalidDataException("A composed checkpoint leaked a tensor.");
        }
        finally { root.Delete(true); }
    }

    private static async Task AdaptAudioVideoAsync(string reference, string export, string file,
        DirectoryInfo destination, CancellationToken ct)
    {
        const string language = "local/language", revision = "3af9ddb77eda02834413693b40587967a5e1f764";
        string scenario = Path.Combine(reference, "composed", export);
        using var hub = new HubClient(new RepositoryFixture(
            new(RepositoryFixture.Repository, RepositoryFixture.Revision, scenario),
            new(VideoBasis, VideoRevision, Path.Combine(reference, "native")),
            new(language, revision, Path.Combine(reference, "library"))));
        var pins = new Dictionary<string, string>(StringComparer.Ordinal) { [language] = language + "@" + revision };
        var choice = new PipelineAdapter(VideoSelection, "adapter.safetensors", "alphaOverRank", .75, 4, Version: 2)
        {
            BasisFile = file + ".safetensors"
        };
        var pair = await VideoBindingAsync(hub, RepositoryFixture.Repository, RepositoryFixture.Revision, choice,
            DiffusionArchitecture.Ltx, 7, ct, dependencies: pins);
        await RejectCheckpointChangesAsync(hub, pair.Catalog, pair.Replay, ct);
        await CheckNativeStagesAsync(hub, pair.Catalog, pair.Worker, pair.Replay, scenario,
            destination.CreateSubdirectory(file), false, ct);
    }

    private static async Task AdaptExpertsAsync(string directory, DirectoryInfo destination, bool dual, CancellationToken ct)
    {
        const string id = "local/adapter";
        using var hub = new HubClient(new QuantizedSource(directory,
            new RepositoryFixture.Snapshot(id, VideoRevision, Path.Combine(directory, "adapters"))));
        string selected = RepositoryFixture.Repository + (dual ? "/HighNoise" : "");
        var choice = new PipelineAdapter(selected + "@" + RepositoryFixture.Revision, "video.safetensors",
            "alphaOverRank", .75, 4, Version: 2)
        {
            BasisFile = dual ? "Small-HighNoise-Q4_K_M.gguf" : "Small-Q4_K_M.gguf"
        };
        var pair = await VideoBindingAsync(hub, id, VideoRevision, choice, DiffusionArchitecture.Wan, 3, ct,
            dual ? 3 : 0, QuantizedSource.Pins);
        var packed = pair.Worker.Index!.Where(t => t.Ggml == GgmlType.Q4_K).ToArray();
        if (packed.Length == 0 || packed.Any(t => t.Name.StartsWith("transformer_2.", StringComparison.Ordinal)) != dual)
            throw new InvalidDataException("The selected GGUF experts were expanded, replaced or mixed.");
        await RejectCheckpointChangesAsync(hub, pair.Catalog, pair.Replay, ct);
        await CheckNativeStagesAsync(hub, pair.Catalog, pair.Worker, pair.Replay, directory, destination, false, ct);
        if (!dual)
            await CheckNativeStagesAsync(hub, pair.Catalog, pair.Worker, pair.Replay, directory, destination, true, ct);
    }

    private static async Task AdaptPackedAsync(string reference, string export, string scenario, string style,
        DirectoryInfo root, CancellationToken ct, bool flat = false)
    {
        const string id = "local/state", revision = "840c82ba8d5f72ef787e1de1706620254bf912e8";
        bool gguf = export == "gguf";
        var choice = PackedChoice(style) with
        {
            Version = 2,
            Basis = id + "@" + revision,
            BasisFile = gguf ? "mixed.gguf" : export + ".safetensors"
        };
        string adapters = Path.Combine(scenario, "adapters");
        string test = export + "-" + style + (flat ? "-flat" : "");
        if (flat) adapters = FlatAdapter(adapters, choice.File, root.CreateSubdirectory(test + "-names"));
        using var hub = new HubClient(new RepositoryFixture(
            new(RepositoryFixture.Repository, RepositoryFixture.Revision, adapters),
            new(id, revision, Path.Combine(reference, gguf ? "gguf" : "states")),
            new(VideoBasis, VideoRevision, Path.Combine(reference, "library"))));
        var pins = new Dictionary<string, string>(StringComparer.Ordinal) { [VideoBasis] = VideoSelection };
        bool joined = export != "separate";
        var pair = await VideoBindingAsync(hub, RepositoryFixture.Repository, RepositoryFixture.Revision, choice,
            DiffusionArchitecture.Packed, style == "direct" || !joined ? 18 : 12, ct, dependencies: pins);
        if (pair.Catalog.Network!.Denoising!.Packed!.Transformer.Stacked != joined ||
            gguf && !pair.Worker.Index!.Any(t => t.Ggml == GgmlType.Q4_K))
            throw new InvalidDataException("The physical projection layout changed during adaptation.");
        if (style == "direct" && joined)
        {
            var slices = LowRankProjection.Bind(pair.Worker.Index!, choice).Values
                .Where(x => x.Target == "transformer_blocks.0.attn.qkv_proj").OrderBy(x => x.TargetFirst).ToArray();
            if (slices.Length != 3 || slices.Where((p, i) => p.TargetFirst != i * p.Output ||
                p.Output * 3 != p.TargetRows || p.First != 0).Any())
                throw new InvalidDataException("Independent factors do not cover the correct Q/K/V rows.");
        }
        await RejectCheckpointChangesAsync(hub, pair.Catalog, pair.Replay, ct);
        string expected = Path.Combine(scenario, export == "base" ? style : "adapted");
        await CheckNativeStagesAsync(hub, pair.Catalog, pair.Worker, pair.Replay, expected,
            root.CreateSubdirectory(test), false, ct);
    }

    private static async Task RejectCheckpointChangesAsync(HubClient hub, PipelineBundle catalog,
        HubReadPolicy replay, CancellationToken ct)
    {
        var changed = catalog.Adapter! with { BasisFile = "absent.gguf" };
        if ((catalog with { Adapter = changed }).CacheKey == catalog.CacheKey)
            throw new InvalidDataException("The cache ignored the explicit checkpoint filename.");
        await ExpectFailureAsync(() => hub.InspectAsync(catalog.Repository, catalog.Revision, ct,
            replay with { Adapter = changed }));
        await ExpectFailureAsync(() => hub.InspectAsync(catalog.Repository, catalog.Revision, ct,
            replay with { MaxMetadataBytes = 1024 }));
    }
}
