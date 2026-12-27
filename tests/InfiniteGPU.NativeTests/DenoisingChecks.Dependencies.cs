using System.IO.Compression;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

internal static partial class DenoisingChecks
{
    private static void ComponentDictionaries()
    {
        // Tiny, valid protocol-2 scalar tensor descriptor. The ambiguous cases
        // contain valid dictionaries on both sides so a first-match policy fails.
        static byte[] Wrap(string name, string? other = null, bool unknown = false)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(new byte[] { 0x80, 2 });
            writer.Write("}("u8);
            Dictionary(name);
            if (other != null) Dictionary(other);
            writer.Write("u."u8);
            return stream.ToArray();

            void Dictionary(string wrapper)
            {
                writer.Write((byte)'X');
                writer.Write(wrapper.Length);
                writer.Write(System.Text.Encoding.ASCII.GetBytes(wrapper));
                writer.Write("}X\u0001\0\0\0w"u8);
                writer.Write(unknown ? "cunknown\nfunction\n(("u8 : "ctorch._utils\n_rebuild_tensor\n(("u8);
                writer.Write("X\u0007\0\0\0storagectorch\nFloatStorage\nX\u0001\0\0\00X\u0003\0\0\0cpuK\u0001tQK\0))tRs"u8);
            }
        }

        foreach (string wrapper in new[] { "module", "state_dict" })
            if (TorchStateDictionary.Read(Wrap(wrapper)).Tensors.Single().Value.Count != 1)
                throw new InvalidDataException("A single wrapped tensor was not read.");
        foreach (byte[] bytes in new[] { Wrap("module", "state_dict"), Wrap("state_dict", "module"),
            Wrap("module", "metadata"), Wrap("module", "module"), Wrap("other"), Wrap("module", unknown: true) })
        {
            try { _ = TorchStateDictionary.Read(bytes); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("Accepted an ambiguous or unknown dictionary wrapper.");
        }
        Console.WriteLine("PASS single torch.save component, ambiguous wrappers and unknown types.");
    }

    // Pinned public manifests, configurations and tensor directories. No tokenizers,
    // weight bytes, signed addresses or authorization headers are recorded.
    private static async Task DependenciesAsync(string? recording, CancellationToken ct)
    {
        await EmbeddedHeadersAsync(ct);
        using var file = recording == null
            ? typeof(DenoisingChecks).Assembly.GetManifestResourceStream("VideoComponents.json.br")!
            : File.OpenRead(recording);
        using Stream archive = recording == null ? new BrotliStream(file, CompressionMode.Decompress) :
            new GZipStream(file, CompressionMode.Decompress);
        var records = (await JsonSerializer.DeserializeAsync<Recording[]>(archive, cancellationToken: ct))!;
        using var shared = new HeaderRepository();
        var source = new HeaderRepository([.. records, .. shared.Sources]);
        using var hub = new HubClient(source);
        await ParallelHeadersAsync(records.Single(r => r.Id == "IFM/FastPAN2"), ct);
        foreach (var (id, roles) in new (string, string[])[]
        {
            ("tencent/HunyuanVideo-1.5", ["encoders"]),
            ("Efficient-Large-Model/SANA-Video_2.5", ["video_vae", "audio_vae"]),
            ("tencent/HunyuanVideo", ["text_encoder", "text_encoder_2"]),
            ("KlingTeam/UnityVideo", ["video_base"]),
            ("krea/krea-realtime-video", ["text_encoder", "tokenizer", "vae", "scheduler"])
        })
        {
            var root = source.Sources.Single(r => r.Id == id);
            var prompt = new HubReadPolicy { IncludeAlternatives = true, AutoResolveComponents = false };
            try
            {
                _ = await hub.InspectAsync(id, root.Revision, ct, prompt);
                throw new InvalidDataException("A video model selected dependencies without permission.");
            }
            catch (ModelLoadException ex) when (ex.Failure == ModelLoadFailure.NeedsBase &&
                ex.Alternatives?.Components is { } requirements)
            {
                if (!roles.SequenceEqual(requirements.Select(r => r.Role)) ||
                    requirements.SelectMany(r => r.Candidates).Any(c => !HubLocation.Valid(c)))
                    throw new InvalidDataException($"Invalid dependency alternatives for {id}.");
                if (id == "tencent/HunyuanVideo-1.5" && requirements is not
                    [{ Library: "HunyuanVideo15Pipeline", AllowCompatibleSource: true, Optional: false }])
                    throw new InvalidDataException("Glyph conditioning needs both encoders from one source.");
                var pins = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var role in requirements)
                {
                    string choice = role.Candidates.Single();
                    pins.Add(choice, await hub.PinComponentAsync(choice, ct));
                }
                await CheckResolutionAsync(id, root.Revision, source, hub, pins, ct);
            }
        }
        foreach (string invalid in new[] { "../model/a", "owner/model/../file", "owner/model/data.json",
            "owner/model/artifact.safetensors", "owner/model@main", "https://example.com/owner/model" })
            await ExpectFailureAsync(() => hub.PinComponentAsync(invalid, ct));
    }

    private static async Task ParallelHeadersAsync(Recording local, CancellationToken ct)
    {
        var source = new HeaderRepository(local) { PinnedOnly = true };
        using var hub = new HubClient(source);
        var request = new HubReadPolicy { AutoResolveComponents = false };
        var model = await hub.InspectAsync(local.Id, local.Revision, ct, request);
        if (model.ComponentPins.Count != 0 || !model.RequiresComponentRuntime || model.Index?.Length != 2084 ||
            model.Network?.Denoising is not { TextLayers: 30, Layers: 44, Parallel: { Steps: 32, Refiners: 4 } } ||
            !model.Supports("text-to-video") || !model.Supports("image-to-video"))
            throw new InvalidDataException("A local modular video export must expose the trained prediction heads.");
        var worker = await hub.InspectAsync(local.Id, local.Revision, ct, request.ForWorker(model.ForCatalog().CheckpointHeaders()));
        if (model.Bytes != worker.Bytes || !model.Index.Select(t => (t.Name, t.Offset, t.Length)).SequenceEqual(
            worker.Index!.Select(t => (t.Name, t.Offset, t.Length))))
            throw new InvalidDataException("Inconsistent local modular checkpoint on replay.");
        Console.WriteLine($"PASS {local.Id}, {model.Index.Length} tensors, {model.Network.Denoising.Blocks} blocks, " +
            $"{source.Transferred} metadata bytes including replay.");
    }

    private static async Task CheckResolutionAsync(string id, string revision, HeaderRepository source,
        HubClient hub, Dictionary<string, string> pins, CancellationToken ct)
    {
        long initial = source.Transferred;
        var automatic = new HubReadPolicy { IncludeAlternatives = true };
        var worker = new HubReadPolicy(PinnedComponents: pins).ForWorker(null);
        var tampered = new Dictionary<string, string>(pins) { [pins.Keys.First()] = "other/base@" + revision };
        await ExpectFailureAsync(() => hub.InspectAsync(id, revision, ct, worker with { PinnedComponents = tampered }));
        await ExpectFailureAsync(() => hub.InspectAsync(id, revision, ct, worker with { PinnedComponents = null }));
        if (id == "krea/krea-realtime-video")
        {
            var partial = new Dictionary<string, string>(pins);
            partial.Remove(partial.Keys.Last());
            await ExpectFailureAsync(() => hub.InspectAsync(id, revision, ct, worker with { PinnedComponents = partial }));
            var conflict = new Dictionary<string, string>(pins);
            conflict[conflict.Keys.Last()] = pins.Values.Last().Split('@')[0] + "@" + revision;
            await ExpectFailureAsync(() => hub.InspectAsync(id, revision, ct, worker with { PinnedComponents = conflict }));
        }
        foreach (var policy in new[] { automatic, worker })
        {
            source.PinnedOnly = policy == worker;
            try
            {
                var bundle = await hub.InspectAsync(id, revision, ct, policy);
                if (!bundle.RequiresComponentRuntime || !bundle.Supports("text-to-video") ||
                    bundle.Supports("image-to-video") || bundle.Network?.Denoising == null ||
                    !Matches(bundle.ForCatalog().ComponentPins))
                    throw new InvalidDataException("The selected video components differ on the worker.");
                var path = bundle.Network.Denoising;
                if (id == "tencent/HunyuanVideo") CheckPackedOffsets(bundle);
                if (id == "KlingTeam/UnityVideo" && (path.Streams?.Paired != true ||
                    bundle.Files.Count(f => f.Remote.EndsWith(".safetensors", StringComparison.Ordinal)) != 1) ||
                    id == "krea/krea-realtime-video" && path.Streams is not { BlockFrames: 3, HistoryFrames: 3 } ||
                    id == "tencent/HunyuanVideo" && path.DualStream is not { SingleLayers: 40, Refiners: 2 } ||
                    id == "tencent/HunyuanVideo-1.5" && (path.DualStream is not { Glyph: true } || path.Blocks != 29 ||
                        bundle.Files.Any(f => f.Component != null &&
                            !(f.Remote.StartsWith("text_encoder/", StringComparison.Ordinal) ||
                              f.Remote.StartsWith("text_encoder_2/", StringComparison.Ordinal) ||
                              f.Remote == "tokenizer/tokenizer.json"))) ||
                    id == "Efficient-Large-Model/SANA-Video_2.5" &&
                        (path.AudioVideo?.Transformer is not { Layers: 40, AudioChannels: 64, AudioWidth: 1408 } ||
                         path.TextLayers != 36 || bundle.Layout?.Diffusion is not { SpatialScale: 32, TemporalScale: 8 }))
                    throw new InvalidDataException("The selected video stream layout is incorrect.");
                if (policy == automatic)
                    Console.WriteLine($"  {id} {bundle.Index!.Length} tensors, {path.Blocks} blocks.");
            }
            finally { source.PinnedOnly = false; }
        }
        Console.WriteLine($"PASS {id} dependencies and replay, {source.Transferred - initial} bytes from metadata only.");

        bool Matches(IReadOnlyDictionary<string, string> used) => used.Count == pins.Count &&
            used.All(p => pins.TryGetValue(p.Key, out string? pin) && p.Value == pin);
    }

    private static void CheckPackedOffsets(PipelineBundle bundle)
    {
        // The packed QKV matrix in data/230 crosses 4 GiB. Its bias (231)
        // already needs a 24-byte descriptor, including for all three views.
        const string prefix = "transformer.transformer_blocks.";
        var index = bundle.Index!.ToDictionary(t => t.Name, StringComparer.Ordinal);
        if (index[prefix + "9.attn.add_q_proj.weight"].Offset != 4_266_866_176 ||
            index[prefix + "9.attn.add_q_proj.bias"].Offset != 4_323_489_408 ||
            index[prefix + "9.attn.add_k_proj.bias"].Offset != 4_323_495_552 ||
            index[prefix + "9.attn.add_v_proj.bias"].Offset != 4_323_501_696 ||
            index[prefix + "9.attn.norm_added_q.weight"].Offset != 4_323_507_968 ||
            index[prefix + "4.attn.to_q.bias"].Offset != 25_642_219_648)
            throw new InvalidDataException("A packed projection shifted at the ZIP64 boundary.");
    }
}
