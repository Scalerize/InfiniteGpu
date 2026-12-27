using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

internal static partial class DenoisingChecks
{
    // Public Apache-2.0 snapshots, pinned in the resource. Only sanitized manifests,
    // small JSON descriptions, SafeTensors directories, GGUF directories and torch.save
    // metadata are included. Any attempted read of a weight fails the test.
    private sealed record Segment(string Name, long Offset, byte[] Data);
    private sealed record Recording(JsonElement Manifest, Segment[] Segments)
    {
        internal string Id => Manifest.GetProperty("id").GetString()!;
        internal string Revision => Manifest.GetProperty("sha").GetString()!;
    }

    private sealed class HeaderRepository : HttpMessageHandler
    {
        internal readonly Recording[] Sources;
        private long _transferred;
        internal long Transferred => Interlocked.Read(ref _transferred);
        internal bool PinnedOnly { get; set; }
        internal HeaderRepository(params Recording[] sources) => Sources = sources;
        internal HeaderRepository()
        {
            using var stream = typeof(DenoisingChecks).Assembly.GetManifestResourceStream("WanVideoHeaders.json.br")!;
            using var data = new BrotliStream(stream, CompressionMode.Decompress);
            Sources = JsonSerializer.Deserialize<Recording[]>(data)!;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            if (uri.Scheme != "https" || uri.Host != "huggingface.co" ||
                request.Headers.Authorization != null || request.Method != HttpMethod.Get)
                throw new InvalidOperationException("The inspection escaped the public repository.");
            string path = Uri.UnescapeDataString(uri.AbsolutePath);
            foreach (var source in Sources)
            {
                string manifest = "/api/models/" + source.Id + "/revision/";
                if (path == manifest + source.Revision || !PinnedOnly && path == manifest + "main")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(source.Manifest)) });
                string root = "/" + source.Id + "/resolve/" + source.Revision + "/";
                if (!path.StartsWith(root, StringComparison.Ordinal)) continue;
                string file = path[root.Length..];
                long bytes = source.Manifest.GetProperty("siblings").EnumerateArray()
                    .Single(item => item.GetProperty("rfilename").GetString() == file).GetProperty("size").GetInt64();
                var range = request.Headers.Range?.Ranges.Single();
                long first = range?.From ?? 0;
                long last = range?.To ?? bytes - 1;
                var part = source.Segments.SingleOrDefault(p => p.Name == file &&
                    first >= p.Offset && last < p.Offset + p.Data.LongLength);
                if (part == null || last < first || last >= bytes)
                    throw new InvalidOperationException($"Read outside metadata in {file} at {first}-{last}.");
                int length = checked((int)(last + 1 - first));
                Interlocked.Add(ref _transferred, length);
                var content = new ByteArrayContent(part.Data, checked((int)(first - part.Offset)), length);
                content.Headers.ContentLength = length;
                if (range != null) content.Headers.ContentRange = new ContentRangeHeaderValue(first, last, bytes);
                return Task.FromResult(new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
                    { Content = content });
            }
            throw new InvalidOperationException("The provider requested a different model or revision.");
        }
    }

    private static async Task JointHeadersAsync(string directory, CancellationToken ct)
    {
        // The real tokenizer and model metadata stay outside the repository.
        byte[] Read(string name) => File.ReadAllBytes(Path.Combine(directory, name.Replace('/', '_')));
        var metadata = JsonSerializer.Deserialize<JsonElement>(Read("manifest.json"));
        string[] descriptors = ["model_index.json", "scheduler/scheduler_config.json", "transformer/config.json",
            "text_encoder/config.json", "vae/config.json", "tokenizer/added_tokens.json",
            "tokenizer/special_tokens_map.json", "tokenizer/tokenizer_config.json"];
        var files = descriptors.Select(name => new Segment(name, 0, Read(name))).ToList();
        files.Add(new("tokenizer/spiece.model", 0, Read("tokenizer/spiece.model.header")));
        foreach (var name in new[] { "text_encoder/model-00001-of-00002.safetensors",
            "text_encoder/model-00002-of-00002.safetensors", "transformer/diffusion_pytorch_model-00001-of-00002.safetensors",
            "transformer/diffusion_pytorch_model-00002-of-00002.safetensors", "vae/diffusion_pytorch_model.safetensors" })
            files.Add(new(name, 0, [.. Read(name + ".start"), .. Read(name + ".header")]));
        var source = new HeaderRepository(new Recording(metadata, [.. files])) { PinnedOnly = true };
        using var hub = new HubClient(source);
        var bundle = await hub.InspectAsync("zai-org/CogVideoX-5b", "8fc5b281006c82b82d34fd2543d2f0ebb4e7e321", ct);
        if (!bundle.RequiresComponentRuntime || bundle.Architecture != DiffusionArchitecture.CogVideo ||
            bundle.Index?.Length != 1679 || bundle.Network?.Denoising is not
                { TextLayers: 24, Layers: 42, Channels: 3072, Blocks: 27, Joint.HeadWidth: 64 } ||
            !bundle.Supports("text-to-video") || bundle.Supports("image-to-video") || bundle.SentencePiece == null)
            throw new InvalidDataException("A joint text and video transformer needs all its components.");
        var catalog = bundle.ForCatalog();
        var worker = await hub.InspectAsync(catalog.Repository, catalog.Revision, ct,
            new HubReadPolicy().ForWorker(catalog.CheckpointHeaders()));
        if (catalog.SentencePiece != worker.SentencePiece || catalog.Bytes != worker.Bytes)
            throw new InvalidDataException("The joint component repository changed during replay.");
        Console.WriteLine($"PASS {bundle.Repository}, {bundle.Index.Length} tensors, {source.Transferred} bytes including replay.");
    }

    private static async Task HeadersAsync(CancellationToken ct)
    {
        const string video = "Wan-AI/Wan2.2-TI2V-5B";
        const string revision = "921dbaf3f1674a56f47e83fb80a34bac8a8f203e";
        var source = new HeaderRepository { PinnedOnly = true };
        using var hub = new HubClient(source);
        var bundle = await hub.InspectAsync(video, revision, ct);
        if (!bundle.RequiresComponentRuntime || bundle.Architecture != DiffusionArchitecture.Wan ||
            bundle.Index?.Length != 1263 || bundle.Index.Sum(t => t.Length) != 34_179_726_192 ||
            bundle.Bytes != 34_196_899_740 || source.Transferred != 283_976 ||
            bundle.Network?.Denoising is not { TextLayers: 24, Layers: 30, Channels: 3072, Blocks: 32 } ||
            !bundle.Supports("text-to-video") || !bundle.Supports("image-to-video"))
            throw new InvalidDataException("A native TI2V repository must support both conditioning paths.");
        // UMT5 storages 0, 155, 156, 157 and 99 (ZIP directory order is lexicographic).
        // Record 155 straddles 4 GiB. Only the subsequent local headers need wide descriptors.
        var text = bundle.Index.Where(t => t.Name.StartsWith("text_encoder.", StringComparison.Ordinal))
            .ToDictionary(t => t.Name, StringComparer.Ordinal);
        if (text.Count != 242 || text.Values.Any(t => t.Offset % 64 != 0) ||
            text["text_encoder.shared.weight"].Offset != 48_704 ||
            text["text_encoder.encoder.block.15.layer.0.SelfAttention.o.weight"].Offset != 4_264_750_528 ||
            text["text_encoder.encoder.block.15.layer.1.layer_norm.weight"].Offset != 4_298_305_088 ||
            text["text_encoder.encoder.block.15.layer.1.DenseReluDense.wi_0.weight"].Offset != 4_298_313_408 ||
            text["text_encoder.encoder.block.9.layer.1.DenseReluDense.wo.weight"].Offset != 11_278_014_144)
            throw new InvalidDataException("Unexpected tensor offsets across the torch.save ZIP64 boundary.");
        var catalog = bundle.ForCatalog();
        var headers = catalog.CheckpointHeaders()!;
        var policy = new HubReadPolicy().ForWorker(headers);
        var worker = await hub.InspectAsync(video, revision, ct, policy);
        if (!worker.Index!.Select(t => (t.Name, t.Offset, t.Length)).SequenceEqual(
                bundle.Index.Select(t => (t.Name, t.Offset, t.Length))) ||
            !catalog.RequiresComponentRuntime || headers.Count != 2 || catalog.Index != null ||
            !catalog.ForTask("text-to-video", 32).Network!.TextConditionOnly ||
            catalog.ForTask("image-to-video", 32).Network!.TextConditionOnly)
            throw new InvalidDataException("Inconsistent checkpoint binding after catalog replay.");
        headers.First().Value[0] ^= 1;
        await ExpectFailureAsync(() => hub.InspectAsync(video, revision, ct, policy));
        await ExpectFailureAsync(() => hub.InspectAsync(video, revision, ct, new(MaxHeaderBytes: 1024)));
        await ExpectFailureAsync(() => hub.InspectAsync(video, revision, ct, new(MaxMetadataBytes: 16 << 20)));
        await ExpectFailureAsync(() => hub.InspectAsync(video, revision, ct, new(MaxFiles: 4)));
        Console.WriteLine("PASS pinned Wan TI2V, 1263 tensors, 283976 header and configuration bytes, text/image, replay and limits.");
        await GgufHeadersAsync(source, hub, ct);
    }

    private static async Task GgufHeadersAsync(HeaderRepository source, HubClient hub, CancellationToken ct)
    {
        int variants = 0;
        foreach (var recording in source.Sources.Where(s => s.Segments.Any(p => p.Name.EndsWith(".gguf"))))
        {
            variants++;
            bool dual = recording.Segments.Length == 2;
            string origin = recording.Manifest.GetProperty("cardData").GetProperty("base_model")[0].GetString()!;
            var basis = source.Sources.Single(s => s.Id == origin);
            source.PinnedOnly = false;
            var model = await hub.InspectAsync(recording.Id, recording.Revision, ct);
            var catalog = model.ForCatalog();
            if (!catalog.RequiresComponentRuntime || catalog.ComponentPins.Count != 1 ||
                catalog.ComponentPins[origin] != origin + "@" + basis.Revision ||
                model.Index?.Length != (dual ? 2626 : 1263) ||
                model.Index.Count(t => t.Ggml is GgmlType.Q4_K or GgmlType.Q6_K) != (dual ? 800 : 300) ||
                !catalog.Supports("text-to-video") || catalog.Supports("image-to-video") == dual ||
                catalog.Network?.Denoising?.ExpertPartitionVersion.HasValue != dual ||
                model.Files.Any(f => f.Component?.Repository == origin && f.Remote.EndsWith(".safetensors")))
                throw new InvalidDataException("The selected GGUF denoiser was replaced or lost its base.");
            if (dual) CheckExpertLayout(model);
            source.PinnedOnly = true;
            var replay = new HubReadPolicy(PinnedComponents: catalog.ComponentPins).ForWorker(catalog.CheckpointHeaders());
            var selected = recording.Id + "/" + recording.Segments[^1].Name;
            var worker = await hub.InspectAsync(selected, recording.Revision, ct, replay);
            if (!model.Index.Select(t => (t.Name, t.Ggml, t.Offset, t.Length)).SequenceEqual(
                    worker.Index!.Select(t => (t.Name, t.Ggml, t.Offset, t.Length))) || model.Bytes != worker.Bytes)
                throw new InvalidDataException("Explicit and default GGUF choices disagree.");
            var rebuilt = await hub.MeasureAsync(catalog with { Layout = null }, replay, ct);
            if (!rebuilt.Layout!.Blocks.AsSpan().SequenceEqual(model.Layout!.Blocks))
                throw new InvalidDataException("The pinned GGUF ranges changed after dropping the tensor directory.");
            await ExpectFailureAsync(() => hub.InspectAsync(recording.Id, recording.Revision, ct,
                replay with { PinnedComponents = null }));
            await ExpectFailureAsync(() => hub.InspectAsync(recording.Id, recording.Revision, ct,
                replay with { PinnedComponents = new Dictionary<string, string> { [origin] = "other/base@" + basis.Revision } }));
            Console.WriteLine($"PASS {recording.Id} Q4_K_M, {model.Index.Length} tensors, immutable base and explicit selection.");
        }
        if (variants != 3) throw new InvalidDataException("Missing GGUF fixtures.");
    }

    private static async Task ExpectFailureAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { return; }
        throw new InvalidDataException("Invalid checkpoint was accepted.");
    }
}
