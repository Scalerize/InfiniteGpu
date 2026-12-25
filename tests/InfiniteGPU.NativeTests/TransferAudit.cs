using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;

/// <summary>Compare actual HTTP byte ranges and staged bytes against a pinned local copy, before and after a cache hit.</summary>
internal static partial class TransferAudit
{
    // Match the server's post-placement reservation for a linear visual stack.
    private static PipelineStage LinearStage(DeviceStage placement, PipelineLayout layout, PipelineRuntimeLimits limits)
    {
        var stage = placement.Stage;
        long room = Math.Min(placement.MemoryLimit - stage.MemoryBytes, (long)limits.MatrixWorkspaceMiB << 20);
        long extra = placement.StreamFromBytes == 0 && limits.MatrixRelativeTolerance > 0
            ? layout.MatrixWorkspace(stage.Range, layout.Network.Positions, room) : 0;
        return new PipelineStage(stage.Range.Start, stage.Range.Count, checked(stage.MemoryBytes + extra),
            stage.DownloadBytes, extra) { StreamFromBytes = placement.StreamFromBytes };
    }

    internal static async Task VerifyAsync(string checkpoint, int stages, string[] remote, CancellationToken ct)
    {
        if (remote.Length is not (0 or 2)) throw new ArgumentException("Expected audit folder stages [repository revision].");
        string repository = remote.Length == 0 ? RepositoryFixture.Repository : remote[0];
        string revision = remote.Length == 0 ? RepositoryFixture.Revision : remote[1];
        if (!HubRevision.ValidName(repository) || !HubRevision.ValidCommit(revision)) throw new ArgumentException("Pin the revision.");
        var observer = new Observer($"/{repository}/resolve/{revision}/", remote.Length == 0
            ? new RepositoryFixture(checkpoint) : new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        using var hub = new HubClient(observer);
        var policy = new HubReadPolicy();
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(repository, revision, ct), policy, ct);
        var network = bundle.Network!;
        var weights = bundle.Index ?? throw new InvalidDataException("Index missing.");
        var sources = bundle.Files.Where(HubClient.IsCheckpointSource).ToDictionary(f => f.Name);
        var measured = weights.Select(t => t with { File = sources[t.File].Remote }).ToArray();
        if (remote.Length == 0) VerifyProcessor(bundle, checkpoint, observer);
        long headers = observer.Validate(measured, [], sources.Values);
        Console.WriteLine($"{bundle.Architecture} {weights.Length} tensors {weights.Sum(w => w.Length)} bytes, inspection {headers} bytes, zero weight bytes.");
        if (stages == 0) return; // Inspection-only run for checkpoints whose tensor payload is not needed.
        var plan = PipelinePlanner.PlaceBlocks(bundle.Layout!, 1, long.MaxValue, stages, stages, new long[network.Blocks]);
        var cache = Directory.CreateTempSubdirectory("InfiniteGPU-Audit-");
        try
        {
            foreach (var item in plan)
            {
                var range = item.Range;
                var expected = measured.Where(t => network.Includes(t.Name, range)).ToArray();
                for (int pass = 0; pass < 2; ++pass)
                {
                    var target = Directory.CreateTempSubdirectory("InfiniteGPU-Range-");
                    try
                    {
                        long received = await TensorCache.StagePipelineAsync(cache.FullName, checked(bundle.Bytes * 2),
                            bundle, range, target.FullName,
                            token => hub.MaterializeAsync(bundle, range, policy, target.FullName, token), ct);
                        var archive = new SafeTensorArchive(target.FullName);
                        VerifyArchive(archive, expected, checkpoint);
                        if (pass == 0)
                        {
                            long traffic = observer.Validate(measured, expected, sources.Values);
                            Console.WriteLine($"blocks {range.Start}+{range.Count} {expected.Length} tensors, {expected.Sum(t => t.Length)} assigned bytes, {traffic} HTTP weight-file bytes");
                        }
                        else if (received != 0 || !observer.Empty)
                            throw new InvalidDataException("Cache hit downloaded data.");
                    }
                    finally { target.Delete(true); }
                }
            }
        }
        finally { cache.Delete(true); }
        Console.WriteLine("PASS no unassigned weights, every staged tensor byte identical, warm cache downloaded zero bytes.");
    }

    private static void VerifyProcessor(PipelineBundle bundle, string checkpoint, Observer observer)
    {
        const string metadata = "preprocessor_config.json";
        var network = bundle.ForCatalog().Network!;
        int worker = network switch
        {
            { Windows.Acoustic: true } => Configuration.ReadOrDefault<AudioPatchSettings>(checkpoint, metadata).SamplingRate,
            { Family: PipelineFamily.SpeechEncoder } => Configuration.ReadOrDefault<AcousticSettings>(checkpoint, metadata).SamplingRate,
            { Family: PipelineFamily.AudioFeatures } => Configuration.ReadOrDefault<WaveformProcessor>(checkpoint, metadata).SamplingRate,
            { Family: PipelineFamily.Vision } when bundle.Supports("audio-feature-extraction") =>
                Configuration.ReadOrDefault<SpectrogramSettings>(checkpoint, metadata).SamplingRate,
            _ => 0
        };
        if (worker == 0) return;
        if (worker != network.SampleRate || worker != bundle.Layout!.Network.SampleRate)
            throw new InvalidDataException("Catalog, planner and worker selected different sample rates.");
        var file = bundle.Files.FirstOrDefault(f => f.Name == metadata);
        if (file != null) observer.ExpectOnce(file);
        Console.WriteLine($"PASS processor {worker} Hz, {file?.Bytes ?? 0} metadata bytes, same rate in worker and catalog.");
    }

    private static void VerifyArchive(SafeTensorArchive archive, WeightSlice[] expected, string checkpoint)
    {
        if (archive.Tensors.Count != expected.Length) throw new InvalidDataException("Unexpected tensors in sandbox.");
        var buffer = new byte[128 * 1024];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var source in expected)
        {
            var result = archive.Resolve(source.Name);
            if (source.Length != result.Length || source.DType != result.DType ||
                !source.Dimensions.SequenceEqual(result.Dimensions) ||
                !Digest(Path.Combine(checkpoint, source.File), source).SequenceEqual(Digest(result.File, result)))
                throw new InvalidDataException("Staged weights differ from pinned weights.");
        }

        byte[] Digest(string path, WeightSlice slice)
        {
            if (slice.SourceLayout?.Kernel == true) return RepositoryFixture.KernelDigest(path, slice);
            using var stream = File.OpenRead(path);
            stream.Position = slice.Offset;
            for (long left = slice.Length; left > 0;)
            {
                int read = (int)Math.Min(buffer.Length, left);
                stream.ReadExactly(buffer, 0, read);
                hash.AppendData(buffer, 0, read);
                left -= read;
            }
            return hash.GetHashAndReset();
        }
    }

    private readonly record struct Interval(string File, long From, long End);

    private sealed class Observer(string prefix, HttpMessageHandler handler) : DelegatingHandler(handler)
    {
        private readonly ConcurrentDictionary<Uri, string> _redirects = new();
        private readonly ConcurrentQueue<Interval> _received = new();
        internal bool Empty => _received.IsEmpty;

        internal void ExpectOnce(PipelineFile file)
        {
            var reads = _received.Where(e => e.File == file.Remote).ToArray();
            if (reads is not [{ From: 0 } single] || Math.Min(single.End, file.Bytes) != file.Bytes)
                throw new InvalidDataException("Expected one complete processor metadata request.");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            string path = Uri.UnescapeDataString(uri.AbsolutePath);
            string? file = path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : _redirects.GetValueOrDefault(uri);
            var response = await base.SendAsync(request, ct);
            if (file != null && response.Headers.Location is { } location)
                _redirects[new Uri(uri, location)] = file;
            if (file != null && response.IsSuccessStatusCode && request.Method == HttpMethod.Get)
            {
                if (response.StatusCode == HttpStatusCode.PartialContent &&
                    response.Content.Headers.ContentRange is { From: long start, To: long end })
                    _received.Enqueue(new(file, start, end + 1));
                else _received.Enqueue(new(file, 0, response.Content.Headers.ContentLength ?? long.MaxValue));
            }
            return response;
        }

        internal long Validate(WeightSlice[] weights, WeightSlice[] expected, IEnumerable<PipelineFile> files)
        {
            long total = 0;
            foreach (var file in files)
            {
                var events = _received.Where(e => e.File == file.Remote).ToArray();
                total += events.Sum(e => Math.Min(file.Bytes, e.End) - e.From);
                var assigned = expected.Where(t => t.File == file.Remote).ToArray();
                foreach (var tensor in weights.Where(t => t.File == file.Remote))
                {
                    long end = tensor.Offset + tensor.Length;
                    long actual = events.Sum(e => Math.Max(0, Math.Min(end, e.End) - Math.Max(tensor.Offset, e.From)));
                    // Names may alias the same physical storage in a torch.save ZIP.
                    bool included = assigned.Any(t => t.Offset == tensor.Offset && t.Length == tensor.Length);
                    if (included ? actual < tensor.Length : actual != 0)
                        throw new InvalidDataException($"Unexpected byte count for {tensor.Name}: {actual}, included={included}.");
                }
            }
            _received.Clear();
            return total;
        }
    }
}
