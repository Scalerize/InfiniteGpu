using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Diffusion;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    // DenoisingChecks.Reference.py builds all inputs offline from fixed seeds, using
    // the upstream modules for the expected values and no real pretrained weights.
    private static async Task NativeAsync(string reference, CancellationToken ct, bool project = false, bool guided = false)
    {
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-NativeVideo-");
        try
        {
            foreach (var kind in new[] { "ti2v", "t2v", "dual", "fp8", "gguf", "dual-gguf" })
            {
                ct.ThrowIfCancellationRequested();
                string expected = Path.Combine(reference, kind);
                var source = Path.Combine(expected, "source");
                var dir = root.CreateSubdirectory(kind);
                if (kind == "fp8") source = await CreateModelOptAsync(source, expected, dir, ct);
                bool gguf = kind is "gguf" or "dual-gguf";
                bool image = kind is "ti2v" or "gguf";
                using var hub = new HubClient(gguf ? new QuantizedSource(expected) : new RepositoryFixture(source));
                var inspected = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct,
                    gguf ? new(PinnedComponents: QuantizedSource.Pins) : null);
                var catalog = inspected.ForCatalog();
                if (inspected.Index == null || catalog.Index != null || !catalog.RequiresComponentRuntime ||
                    catalog.Architecture != DiffusionArchitecture.Wan || !catalog.Supports("text-to-video") ||
                    catalog.Supports("image-to-video") != image ||
                    catalog.Network?.Denoising is not { TextLayers: 2, Layers: 2 } structure ||
                    structure.ExpertBoundary.HasValue != (kind is "dual" or "fp8" or "dual-gguf") ||
                    structure.Blocks != (structure.ExpertBoundary.HasValue ? 11 : 10) ||
                    structure.ExpertPartitionVersion.HasValue != structure.ExpertBoundary.HasValue ||
                    inspected.Index.Any(t => t.Ggml == GgmlType.Q4_K) != gguf ||
                    (catalog.Network.PackedRows != null) != (kind == "fp8") ||
                    catalog.Files.Any(f => f.IsDescription && (f.Content == null || f.Digest == null)))
                    throw new InvalidDataException("Incorrect native pipeline catalog.");
                var headers = catalog.CheckpointHeaders();
                if (kind != "fp8" && headers?.Count != 2)
                    throw new InvalidDataException("The two torch.save directories were not retained.");
                var policy = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(headers);
                var worker = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy);
                if (!inspected.Index.Select(t => (t.Name, t.File, t.Offset, t.Length)).SequenceEqual(
                    worker.Index!.Select(t => (t.Name, t.File, t.Offset, t.Length))))
                    throw new InvalidDataException("The provider resolved different tensor bindings from the catalog.");
                await CheckNativeStagesAsync(hub, catalog, worker, policy, expected, dir, false, ct, project, guided);
                if (image) await CheckNativeStagesAsync(hub, catalog, worker, policy, expected, dir, true, ct, project, guided);
                if (Tensor.TotalCount != count) throw new InvalidDataException("Native diffusion leaked a tensor.");
            }
        }
        finally { root.Delete(true); }
    }

    private sealed class QuantizedSource(string folder, params RepositoryFixture.Snapshot[] additional) :
        DelegatingHandler(new RepositoryFixture(
            new(RepositoryFixture.Repository, RepositoryFixture.Revision, Path.Combine(folder, "quantized")),
            [new(Base, Revision, Path.Combine(folder, "source")), .. additional]))
    {
        private const string Base = "local/base";
        private const string Revision = "9caf3e125b2bcd84728a6bd6da8a2ddf480a75ef";
        internal static readonly Dictionary<string, string> Pins = new() { [Base] = Base + "@" + Revision };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/" + Base + "/resolve/", StringComparison.Ordinal) &&
                path.EndsWith(".safetensors", StringComparison.Ordinal))
                throw new InvalidOperationException("The selected GGUF was silently replaced by the dense base.");
            var response = await base.SendAsync(request, ct);
            if (!path.StartsWith("/api/models/" + RepositoryFixture.Repository + "/", StringComparison.Ordinal))
                return response;
            using var original = response.Content;
            var json = JsonNode.Parse(await original.ReadAsByteArrayAsync(ct))!.AsObject();
            json["cardData"] = new JsonObject { ["base_model"] = Base };
            response.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(json));
            return response;
        }
    }

    private static async Task JointAsync(string reference, CancellationToken ct, bool project = false, bool guided = false)
    {
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-JointVideo-");
        try
        {
            using var hub = new HubClient(new RepositoryFixture(Path.Combine(reference, "source")));
            var inspected = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
            var catalog = inspected.ForCatalog();
            if (!catalog.RequiresComponentRuntime || catalog.Architecture != DiffusionArchitecture.CogVideo ||
                catalog.Network?.Denoising is not { TextLayers: 2, Layers: 2, Blocks: 5, Joint.Residuals: 2 } ||
                catalog.Supports("image-to-video") || !catalog.Supports("text-to-video"))
                throw new InvalidDataException("Incorrect joint attention catalog.");
            var policy = new HubReadPolicy().ForWorker(catalog.CheckpointHeaders());
            var worker = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy);
            await CheckNativeStagesAsync(hub, catalog, worker, policy, reference, root.CreateSubdirectory("cog"), false, ct, project, guided);
            if (Tensor.TotalCount != count) throw new InvalidDataException("Joint diffusion leaked a tensor.");
        }
        finally { root.Delete(true); }
    }

    private static (Dictionary<string, string> Pins, RepositoryFixture.Snapshot[] Sources) DualStreamSources(
        string reference, bool glyph)
    {
        const string llava = "xtuner/llava-llama-3-8b-v1_1-transformers";
        const string clip = "openai/clip-vit-large-patch14";
        const string first = "b20fb3040caaf5d0b3751c0d86a94efdf5bb007d";
        const string second = "32bd64288804d66eefd0ccbe215aa642df71cc41";
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        if (glyph)
        {
            const string encoders = "offline-tests/dual-encoders";
            pins.Add(encoders, encoders + "@" + first);
            return (pins, [new(encoders, first, Path.Combine(reference, "source"))]);
        }
        pins.Add(llava, llava + "@" + first);
        pins.Add(clip, clip + "@" + second);
        return (pins, [new(llava, first, Path.Combine(reference, "llava")), new(clip, second, Path.Combine(reference, "clip"))]);
    }

    private static async Task DualStreamAsync(string reference, CancellationToken ct, bool glyph = false)
    {
        long count = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-DualStream-");
        try
        {
            foreach (string layout in new[] { "source", "native" })
            {
                var pins = new Dictionary<string, string>(StringComparer.Ordinal);
                RepositoryFixture.Snapshot[] snapshots = [];
                if (layout == "native") (pins, snapshots) = DualStreamSources(reference, glyph);
                using var hub = new HubClient(new RepositoryFixture(
                    new(RepositoryFixture.Repository, RepositoryFixture.Revision, Path.Combine(reference, layout)),
                    snapshots));
                var inspected = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct,
                    new(PinnedComponents: pins) { SelectedComponents = pins });
                var catalog = inspected.ForCatalog();
                string architecture = glyph ? DiffusionArchitecture.GlyphVideo : DiffusionArchitecture.Hunyuan;
                if (!catalog.RequiresComponentRuntime || catalog.Architecture != architecture ||
                    catalog.Network?.Denoising is not { TextLayers: 2, Layers: 2, Blocks: 5, DualStream.Residuals: 2 } ||
                    catalog.Supports("image-to-video") || !catalog.Supports("text-to-video") ||
                    !SamePins(catalog.ComponentPins))
                    throw new InvalidDataException("Incorrect dual-stream catalog.");
                var policy = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(catalog.CheckpointHeaders());
                var worker = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct, policy);
                if (!SamePins(worker.ComponentPins))
                    throw new InvalidDataException("The worker replaced the pinned text encoders.");
                var expected = glyph ? Path.Combine(reference, layout + "-reference") : reference;
                await CheckNativeStagesAsync(hub, catalog, worker, policy, expected,
                    root.CreateSubdirectory((glyph ? "glyph-" : "hunyuan-") + layout), false, ct);
                if (Tensor.TotalCount != count) throw new InvalidDataException("Dual-stream diffusion leaked a tensor.");

                bool SamePins(IReadOnlyDictionary<string, string> actual) => actual.Count == pins.Count &&
                    pins.All(x => actual.TryGetValue(x.Key, out string? selected) && x.Value == selected);
            }
        }
        finally { root.Delete(true); }
    }

    private static async Task CheckNativeStagesAsync(HubClient hub, PipelineBundle catalog, PipelineBundle worker,
        HubReadPolicy policy, string expected, DirectoryInfo directory, bool image, CancellationToken ct, bool project = false, bool guided = false)
    {
        string mode = image ? "image" : "text";
        string task = mode + "-to-video";
        var bundle = worker.ForTask(task, 32);
        var path = bundle.Network!.Denoising;
        int blocks = bundle.Network.Blocks;
        bool temporal = bundle.Architecture == DiffusionArchitecture.TemporalUnet;
        bool joint = path?.Joint != null;
        bool dual = path?.DualStream != null;
        bool glyph = path?.DualStream?.Glyph == true;
        bool coupled = path?.AudioVideo != null;
        bool packed = path?.Packed != null;
        bool ltx = path?.Ltx != null;
        bool parallel = path?.Parallel != null;
        var cache = directory.CreateSubdirectory("cache").FullName;
        var dir = directory.CreateSubdirectory(mode);
        var limits = new PipelineRuntimeLimits
        {
            DiffusionSteps = 5, DiffusionSeed = 42, DiffusionTextLength = 12,
            DiffusionVideoWidth = path?.Packed?.Decoder.DirectPixels == true ? 160 : 64,
            DiffusionVideoHeight = 32, DiffusionVideoFrames = packed ? 37 : joint ? 17 : temporal ? 12 :
                path?.Streams?.Causal == true ? 25 : 9,
            DiffusionFramesPerSecond = packed ? 24 : 8,
            PrefillChunkTokens = 3, DiffusionGuidance = coupled ? 6 : 5,
            PinnedComponents = new(bundle.ComponentPins, StringComparer.Ordinal),
            Adapter = bundle.Adapter
        };
        var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], 32,
            bundle.RequiredRuntime, limits) { ExtendedStreaming = true };
        var inputs = new Dictionary<string, JsonElement>
            { ["prompt"] = JsonSerializer.SerializeToElement(joint || dual || coupled || packed || temporal || parallel || ltx
                ? "v1 v4 v8" : "v1  v4 &amp;#118;8") };
        if (glyph) inputs["prompt"] = JsonSerializer.SerializeToElement("v1 \"îlot\" v8 “îlot”");
        string Folder(string name) => dir.CreateSubdirectory(name).FullName;
        void Prepare(string target)
        {
            if (image) File.Copy(Path.Combine(expected, "input.png"), Path.Combine(target, "input.image"));
        }

        string full = Folder("all");
        await hub.MaterializeAsync(catalog.ForTask(task, 32), new(0, blocks), policy, full, ct);
        string direct = Folder("direct");
        Prepare(direct);
        var all = new SafeTensorArchive(full);
        using (var inference = inference_mode())
        using (var scope = NewDisposeScope())
        using (var weights = new ModelWeights(all, ct, compressed: PipelineRunner.ReadProjections(full, all)))
        using (var random = new Generator((ulong)limits.DiffusionSeed.Value, CPU))
        {
            var stage = new StageContext(direct, full, weights, new(job, inputs), limits, ct);
            var size = new RenderSize(limits.DiffusionVideoWidth, 32, limits.DiffusionVideoFrames);
            if (path?.Ltx is { } visual)
            {
                var partition = new PipelinePartition([new(0, path.TextLayers, 1, 1), new(path.TextLayers, 3, 1, 1)]);
                var first = stage with { Parameters = stage.Parameters with { Partition = partition } };
                var captures = new LtxVideoModel(first, size).Condition();
                Compare("gemma", captures[0].view(1, -1, path.TextLayers, visual.Language.HiddenSize)
                    .transpose(2, 3).contiguous().bytes, 1e-5f);
            }
            IDiffusionModel model = joint ? new CogVideoModel(stage, size) :
                parallel ? new ParallelVideoModel(stage, size) :
                ltx ? new LtxVideoModel(stage, size) :
                packed ? new PackedVideoModel(stage, size) :
                coupled ? new SanaVideoModel(stage, size) :
                temporal ? new StableModel(stage, size) :
                dual ? new HunyuanVideoModel(stage, size, glyph) : new WanModel(stage, size, path!.ExpertBoundary);
            var conditioning = model.Condition();
            Compare("text", conditioning[0].contiguous().bytes, 1e-5f);
            if (dual) Compare("pooled", conditioning[1].contiguous().bytes, 1e-5f);
            if (glyph) Compare("negative", conditioning[2].contiguous().bytes, 1e-5f);
            if (image) Compare("image", conditioning[1].contiguous().bytes, 1e-5f);
            Tensor latents;
            if (model is LtxVideoModel renderer && path!.Ltx!.Transformer.WorldChannels != 0)
            {
                var (state, video) = renderer.RenderWorld(conditioning, random);
                Compare("world", state.contiguous().bytes, 2e-5f);
                latents = video;
            }
            else if (model is CoupledVideoModel audioVideo)
            {
                if (!packed) Compare(ltx ? "audio" : "null", conditioning[1].contiguous().bytes, 1e-5f);
                var streams = audioVideo.DenoiseBoth(conditioning, random);
                Compare("audio.latents", streams.Audio.contiguous().bytes, 2e-5f);
                latents = streams.Video;
            }
            else latents = model.Denoise(conditioning, random);
            Compare(mode + ".latents", latents.contiguous().bytes, 2e-5f);
            Compare(mode + ".frames", model.Decode(latents).contiguous().bytes, 5e-5f);
        }

        var stages = Enumerable.Range(0, blocks).Select(i =>
            new PipelineStage(i, 1, 384 * MiB, bundle.Bytes) { StreamFromBytes = 1 }).ToArray();
        if (project) stages = ProjectPromptStages(bundle, stages);
        if (guided) PairGuidanceStages(bundle, stages, limits, image);
        var chain = new OfflineStageChain(job, inputs, stages, 1, 1, false, Folder, Prepare);
        for (int i = 0; i < stages.Length; i++)
        {
            int block = stages[i].First;
            var range = new LayerRange(block, stages[i].Count)
            {
                Section = stages[i].Tensor is { } section
                    ? new(section.Attention, section.First, section.Count, section.Total) : null
            };
            string location = Folder($"weights-{i}");
            long bytes = await TensorCache.StagePipelineAsync(cache, 128 * MiB, bundle, range, location,
                token => hub.MaterializeAsync(bundle, range, policy, location, token), ct);
            if ((bytes > 0) != (!image || i == 0))
                throw new InvalidDataException("Text and image should share only their unchanged ranges.");
            string restored = Folder($"restored-{i}");
            await TensorCache.StagePipelineAsync(cache, 128 * MiB, bundle, range, restored,
                _ => throw new InvalidDataException("Missed the cached component stage."), ct);
            var archive = new SafeTensorArchive(restored);
            if (archive.Tensors.Any(t => !bundle.Network.Includes(t.Name, range)) ||
                packed && archive.Tensors.Any(t => t.Name.StartsWith("vae.encoder.", StringComparison.Ordinal) ||
                    t.Name.StartsWith("text_encoder.layers.50.", StringComparison.Ordinal)) ||
                (coupled || packed || ltx) && archive.Tensors.Any(t => t.Name.StartsWith("audio_vae.", StringComparison.Ordinal) ||
                    t.Name.Contains("unused.", StringComparison.Ordinal)) ||
                dual && (File.Exists(Path.Combine(restored, "tokenizer_2.json")) != (i == 0 && !glyph) ||
                    archive.Tensors.Any(t => t.Name.Contains("unused.", StringComparison.Ordinal))) ||
                archive.Contains("vae.encoder.conv_in.weight") != (image && i == 0))
                throw new InvalidDataException("Stage contains weights from another task or range.");
            if (File.Exists(Path.Combine(restored, DenoisingPlan.Name)) !=
                (path?.ExpertPartitionVersion != null || range.Section != null))
                throw new InvalidDataException("A legacy or projected stage received the wrong assignment metadata.");
            if (range.Section != null)
                CheckPromptStage(bundle, job, inputs, stages, i, range, archive, Folder($"invalid-{i}"), restored,
                    Path.Combine(Folder($"stage-{i - 1}-0"), "result.bin"), ct);
            if (path?.ExpertPartitionVersion != null)
            {
                if (block == path.Denoise && !image)
                    await ExpertCacheAsync(bundle, hub, policy, cache, range, Folder("merged-weights"), ct);
                if (block == path.LastDenoise)
                    RejectCheckpoint(job, inputs, stages, i, Folder("wrong-schedule"), restored,
                        Path.Combine(Folder($"stage-{i - 1}-0"), "result.bin"), ct);
            }
            var reply = chain.Run(i, restored, false, ct, isolated:
                stages[i].Guidance == null ? null : (work, model, parameters) =>
                    PairedRunAsync(work, model, parameters, ct).GetAwaiter().GetResult());
            string result = Path.Combine(Folder($"stage-{i}-0"), "result.bin");
            if ((project || coupled || parallel || packed || ltx || glyph || path?.ExpertPartitionVersion != null) &&
                i != stages.Length - 1 && new FileInfo(result).Length > bundle.Layout!.Diffusion!.Estimate(
                new(limits.DiffusionVideoWidth, 32, limits.DiffusionVideoFrames, 12, image), 0,
                limits.PrefillChunkTokens).TransferBytes(block, range.Section))
                throw new InvalidDataException("A video activation exceeds its transfer budget.");
            if (project && block == path!.TextLayers && range.Section is { Attention: false, Ends: true })
            {
                byte[] prompt = await File.ReadAllBytesAsync(result, ct);
                int bytesPerPrompt = checked(2 * limits.DiffusionTextLength * path.TextWidth * sizeof(float));
                Compare("text", prompt.AsSpan(33, bytesPerPrompt), 1e-5f, "worker.text");
            }
            if (block == (path?.LastDenoise ?? 1))
            {
                byte[] volume = await File.ReadAllBytesAsync(result, ct);
                int rank = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(volume.AsSpan(17));
                if (rank != (temporal ? 4 : 5)) throw new InvalidDataException("Mismatched latent rank.");
                Compare(mode + ".latents", volume.AsSpan(21 + rank * sizeof(int)), 2e-5f);
            }
            if (i == stages.Length - 1 && (reply.Format != "mp4" || reply.OutputUnits != limits.DiffusionVideoFrames ||
                !File.ReadAllBytes(result).AsSpan(4, 4).SequenceEqual("ftyp"u8)))
                throw new InvalidDataException("The staged worker did not encode the video.");
        }
        int workers = stages.Length + stages.Count(s => s.Guidance != null);
        Console.WriteLine($"PASS {directory.Name} {mode}, pinned replay, compact remapping, cache, {workers} workers and MP4.");

        void Compare(string name, ReadOnlySpan<byte> result, float tolerance, string? label = null)
        {
            var wanted = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(Path.Combine(expected, name + ".f32")).AsSpan());
            var got = MemoryMarshal.Cast<byte, float>(result);
            if (got.Length != wanted.Length) throw new InvalidDataException($"Changed {name} shape.");
            float max = 0;
            for (int i = 0; i < got.Length; i++) max = MathF.Max(max, MathF.Abs(wanted[i] - got[i]));
            Console.WriteLine($"  {directory.Name} {label ?? name} ({got.Length}) max={max:E4}");
            if (!(max <= tolerance)) throw new InvalidDataException($"PyTorch parity failed for {name}.");
        }
    }
}
