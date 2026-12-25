using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

/// <summary>Exercise the ordinary Hub paths through offline, range-aware HTTP responses.</summary>
internal static partial class ConvertedCheckpointChecks
{
    internal static async Task RunAsync(string? sources)
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Convert-");
        try
        {
            if (sources == null) await SyntheticAsync(root);
            else
            {
                var cases = Directory.EnumerateDirectories(sources)
                    .Where(dir => Directory.EnumerateFiles(dir).Any(HubClient.IsConverted)).ToArray();
                Require(cases.Length > 0, "No checkpoint fixtures.");
                foreach (string source in cases)
                    await VerifyAsync(source, root.CreateSubdirectory(Path.GetFileName(source)), null);
            }
        }
        finally { root.Delete(true); }
        Require(Tensor.TotalCount == baseline, "Retained converted tensors.");
    }

    private static async Task VerifyAsync(string source, DirectoryInfo work, SafeTensorArchive? original)
    {
        using var trace = new Trace(new RepositoryFixture(source));
        using var hub = new HubClient(trace);
        var policy = new HubReadPolicy();
        var inspected = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
        var all = inspected.Index ?? throw new InvalidDataException("No selected weights.");
        long metadataTransfer = trace.Bytes;
        int requests = trace.GetRequests();
        var catalog = inspected.ForCatalog();
        var spec = new PipelineJob(catalog.Repository, catalog.Revision, "feature-extraction", catalog.Bytes,
            [], [], 1, PipelineBundle.Runtime);
        var assignment = RoundTrip(spec with { CheckpointHeaders = catalog.CheckpointHeaders() });
        int extra = JsonSerializer.SerializeToUtf8Bytes(assignment).Length - JsonSerializer.SerializeToUtf8Bytes(spec).Length;
        policy = policy.ForWorker(assignment.CheckpointHeaders);
        var bundle = await hub.InspectAsync(assignment.Model, assignment.Revision, default, policy);
        Require(trace.GetRequests() == 0, "Assignment lost the pinned directory.");
        if (original != null) await CheckFallbackAsync(hub, assignment, all, trace);
        var network = bundle.Network!;
        var header = bundle.Files.Where(f => HubClient.IsConverted(f.Name))
            .Sum(f => f.CheckpointHeader?.Length ?? 0);
        Require(header > 0, "Missing compact checkpoint directory.");
        string model = work.CreateSubdirectory("full").FullName;
        await hub.MaterializeAsync(bundle, new(0, network.Blocks), policy, model, default);
        var full = new SafeTensorArchive(model);
        Require(!Directory.EnumerateFiles(model).Any(HubClient.IsConverted), "Original checkpoint reached the sandbox.");
        CompareSource(source, inspected, all, full);
        if (original != null) Compare(full, original, null);
        trace.Check(all, full);
        var selected = new HashSet<string>();
        int stages = Math.Min(3, network.Blocks);
        var plans = PipelinePlanner.PlaceBlocks(bundle.Layout!, 1, long.MaxValue, stages, stages, new long[network.Blocks]);
        int transfers = 0;
        foreach (var plan in plans)
        {
            var range = plan.Range;
            string directory = work.CreateSubdirectory("pipeline" + range.Start).FullName;
            await hub.MaterializeAsync(bundle, range, policy, directory, default);
            var partial = new SafeTensorArchive(directory);
            Compare(partial, full, selected);
            Require(partial.Tensors.All(t => network.Includes(t.Name, range)), "Foreign stage weight.");
            transfers += trace.Check(all, partial);
        }
        Require(selected.Count == full.Tensors.Count, "Incomplete shard coverage.");
        if (network.Family == PipelineFamily.Encoder)
            CompareEncoder(work.FullName, model, spec, plans.Select(p => p.Range).ToArray());
        if (bundle.Decoder != null)
            await DecoderAsync(hub, RoundTrip(bundle.Decoder), trace, work, full, all);
        Console.WriteLine($"PASS {work.Name} {all.Length} tensors, {header} B directory, +{extra} B assignment, " +
            $"{requests} index ranges ({metadataTransfer} B), {plans.Length} stages, {transfers} assigned ranges, byte-exact");
    }

    private static async Task CheckFallbackAsync(HubClient hub, PipelineJob spec, WeightSlice[] all, Trace trace)
    {
        var headers = RoundTrip(spec).CheckpointHeaders!;
        var policy = new HubReadPolicy();
        headers.First().Value[^1] ^= 0x40;
        try
        {
            await hub.InspectAsync(spec.Model, spec.Revision, default, policy.ForWorker(headers));
            throw new InvalidOperationException("Accepted a corrupt directory.");
        }
        catch (InvalidDataException) { }
        Require(trace.GetRequests() == 0, "Read weights after a corrupt directory.");
        var fresh = await hub.InspectAsync(spec.Model, spec.Revision, default, policy.ForWorker(null));
        Require(fresh.Index?.Length == all.Length, "Wrong uncached directory.");
        trace.CheckHeaders(all);
    }

    private static async Task DecoderAsync(HubClient hub, HubRevision revision, Trace trace, DirectoryInfo root,
        SafeTensorArchive full, WeightSlice[] all)
    {
        var config = revision.Config;
        if (revision.BytePairs != null)
        {
            string converted = root.CreateSubdirectory("converted").FullName;
            var bytes = await hub.TokenizerAsync(revision, default);
            File.WriteAllBytes(Path.Combine(converted, "tokenizer.json"), bytes);
            using var leader = new CheckpointTokenizer(converted, root.FullName);
            using var local = new CheckpointTokenizer(Path.Combine(root.FullName, "full"), root.FullName);
            const string text = "Hello world! Déjà vu ?";
            var ids = leader.Ids(text);
            Require(ids.SequenceEqual(local.Ids(text)) && leader.Decode(ids) == text, "BPE disagreement.");
            Console.WriteLine($"PASS split BPE {bytes.Length} B, {ids.Length} tokens ({string.Join(',', ids)})");
        }
        int layers = config.NumHiddenLayers;
        var work = new Workload(12, 3, InferenceOnly: true, ReturnToEmbedding: config.Shape.Tied);
        using var cache = new TensorCache(root.CreateSubdirectory("cache").FullName, 256L << 20);
        var stages = new List<IDecoderStage>();
        try
        {
            for (int i = 0; i < layers; i++)
            {
                var stage = new StageDefinition(config, work, new(i, 1));
                var manifest = await cache.ManifestAsync(hub, revision, stage, default);
                Require(trace.GetRequests() == 0, "Worker rescanned remote headers.");
                var directory = root.CreateSubdirectory("decoder" + i).FullName;
                var transfer = await cache.StageHubAsync(hub, manifest, stage.PeakBytes, directory, default);
                var assigned = new SafeTensorArchive(directory);
                Compare(assigned, full, null);
                Require(trace.Check(all, assigned) == transfer.Requests, "Unexpected decoder request count.");
                var cached = await cache.ManifestAsync(hub, revision, stage, default);
                var replay = await cache.FetchAsync(hub, cached, stage.PeakBytes, default, cachedOnly: true);
                Require(replay.DownloadedBytes == 0 && trace.GetRequests() == 0 &&
                    replay.ReusedBytes == assigned.Tensors.Sum(t => t.Length), "Missed a converted tensor in cache.");
                stages.Add(new DecoderStage(stage, assigned, stage.PeakBytes));
            }
            var single = new StageDefinition(config, work, new(0, layers));
            await using var dense = new DecoderPipeline([new DecoderStage(single, full, single.PeakBytes)]);
            await using var split = new DecoderPipeline(stages);
            stages.Clear();
            var expected = await Generate(dense);
            var actual = await Generate(split);
            Require(expected.Count > 0 && expected.SequenceEqual(actual), "Changed decoder predictions after conversion.");
            Console.WriteLine($"PASS {root.Name} {layers} isolated decoder archives, {actual.Count} matching predictions");
        }
        finally { foreach (var stage in stages) await stage.DisposeAsync(); }

        static async Task<List<PredictedToken>> Generate(DecoderPipeline pipeline)
        {
            var result = new List<PredictedToken>();
            await foreach (var token in pipeline.GenerateAsync([1, 2, 3, 4], 3)) result.Add(token);
            return result;
        }
    }

    private static T RoundTrip<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))!;

    private static void Compare(SafeTensorArchive actual, SafeTensorArchive expected, HashSet<string>? seen)
    {
        foreach (var t in actual.Tensors)
        {
            seen?.Add(t.Name);
            var reference = expected.Resolve(t.Name);
            Require(t.DType == reference.DType && t.Dimensions.SequenceEqual(reference.Dimensions) &&
                Digest(t).SequenceEqual(Digest(reference)), "Changed tensor " + t.Name);
        }
    }

    private static byte[] Digest(WeightSlice tensor)
    {
        using var stream = File.OpenRead(tensor.File);
        stream.Position = tensor.Offset;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        for (long left = tensor.Length; left > 0;)
        {
            int length = (int)Math.Min(left, buffer.Length);
            stream.ReadExactly(buffer.AsSpan(0, length));
            hash.AppendData(buffer.AsSpan(0, length));
            left -= length;
        }
        return hash.GetHashAndReset();
    }

    private sealed class Trace(HttpMessageHandler source) : DelegatingHandler(source)
    {
        private readonly ConcurrentQueue<(string Name, long Start, long End)> _requests = new();
        internal long Bytes => _requests.Sum(r => r.End - r.Start);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string file = Path.GetFileName(request.RequestUri!.AbsolutePath);
            if (HubClient.IsConverted(file) || file.EndsWith(".bin", StringComparison.Ordinal))
            {
                var part = request.Headers.Range?.Ranges.Single() ?? throw new InvalidDataException("Missing weight range.");
                _requests.Enqueue((file, part.From!.Value, part.To!.Value + 1));
            }
            return base.SendAsync(request, ct);
        }

        internal int GetRequests()
        {
            int total = _requests.Count;
            _requests.Clear();
            return total;
        }

        internal void CheckHeaders(WeightSlice[] weights)
        {
            Require(!_requests.IsEmpty, "Uncached inspection did not read the file.");
            while (_requests.TryDequeue(out var request))
                foreach (var weight in weights.Where(weight => weight.File == request.Name))
                    foreach (var part in weight.SourceLayout?.Parts ?? [new TensorPart(weight.Offset, weight.Length)])
                        Require(request.End <= part.Start || request.Start >= part.Start + part.Length,
                            "Uncached inspection fetched unassigned payload.");
        }

        internal int Check(WeightSlice[] weights, SafeTensorArchive assigned)
        {
            int total = 0;
            while (_requests.TryDequeue(out var request))
            {
                total++;
                foreach (var tensor in weights)
                    if (tensor.File == request.Name && request.Start < TensorSource.End(tensor) && tensor.Offset < request.End)
                        Require(assigned.Contains(tensor.Name), "Fetched data belonging to another worker.");
            }
            return total;
        }
    }

    private static void Require(bool value, string error)
    {
        if (!value) throw new InvalidDataException(error);
    }
}
