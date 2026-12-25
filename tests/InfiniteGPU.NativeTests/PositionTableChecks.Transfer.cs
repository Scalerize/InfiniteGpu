using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static partial class PositionTableChecks
{
    internal static async Task VerifyTransfersAsync(CancellationToken ct)
    {
        foreach (bool cross in new[] { false, true })
        {
            var temp = Directory.CreateTempSubdirectory("InfiniteGPU-PositionTransfer-");
            try
            {
                string DirectoryFor(string name) => temp.CreateSubdirectory(name).FullName;
                var config = Configuration(cross, 1024);
                var shape = config.Shape;
                var job = new Workload(16, 8, InferenceOnly: true, SourceWeightBytes: config.SourceWeightBytes,
                    ReturnToEmbedding: true) { StreamWeights = true, PhaseWeights = true, SliceWeightRows = true };
                var definition = new StageDefinition(config, job, new(0, 1));
                string source = DirectoryFor("checkpoint");
                WriteStage(definition, source);
                var revision = new HubRevision(RepositoryFixture.Repository, RepositoryFixture.Revision, false, config);
                var requests = new PhaseRequests(source);
                using var hub = new HubClient(requests);
                long limit = PipelinePlanner.DiskBytes(shape, job, definition.Layers);
                var plan = new WeightPhasePlan(definition, limit);
                var table = plan.Intervals.Single(t => shape.IsPositionTable(t.Tensor.Name));
                Require(table.Count > 1, "The fixture must exercise a multi-phase table.");
                using var cache = new TensorCache(DirectoryFor("cache"), limit);
                var manifest = await cache.ManifestAsync(hub, revision, definition, ct);
                var item = manifest.Weights.Single(t => shape.IsPositionTable(t.Slice.Name));
                var partial = item.Slice with { Length = table.Rows * table.Stride,
                    Dimensions = [table.Rows, shape.Width] };
                var invalid = manifest with { Weights = manifest.Weights.Select(x =>
                    x == item ? item with { Slice = partial } : x).ToArray() };
                bool rejected = false;
                try { await cache.OpenPhasesAsync(hub, invalid, definition.PeakBytes, DirectoryFor("bad"), ct); }
                catch (InvalidDataException) { rejected = true; }
                Require(rejected, "The host accepted an incomplete source as a full tensor.");
                foreach (int context in new[] { 16, 23, 14 })
                {
                    var lease = definition with { Workload = job with { ContextTokens = context } };
                    var layout = new WeightPhasePlan(lease, limit).RowsFor(table.Tensor.Name)!;
                    int count = requests.Count;
                    var again = await cache.ManifestAsync(hub, revision, lease, ct);
                    Require(requests.Count == count && again.Weights.Single(w => w.Slice.Name == item.Slice.Name).Slice.Length ==
                        item.Slice.Length, "A shorter lease invalidated or silently shortened the cached source layout.");
                    string target = DirectoryFor($"worker-{context}");
                    var host = await cache.OpenPhasesAsync(hub, again, lease.PeakBytes, target, ct);
                    requests.Begin(item.Slice, layout.Rows * layout.Stride);
                    VerifyLoads(target, lease, host, layout, ct);
                    Require(requests.PositionBytes == 3 * layout.Rows * layout.Stride,
                        "The Hub range traffic disagrees with the transfer accounting.");
                    requests.End();
                }
            }
            finally { temp.Delete(true); }
        }
    }

    private sealed class PhaseRequests(string source) : DelegatingHandler(new RepositoryFixture(source))
    {
        private int _count;
        private long _positionBytes;
        private long _first, _end;
        internal int Count => Volatile.Read(ref _count);
        internal long PositionBytes => Interlocked.Read(ref _positionBytes);

        internal void Begin(WeightSlice tensor, long length) =>
            (_first, _end, _positionBytes) = (tensor.Offset, tensor.Offset + length, 0);

        internal void End() => _end = 0;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            if (_end > 0)
            {
                var range = request.Headers.Range?.Ranges.Single();
                if (range?.From is not long first || range.To is not long last || first < _first || last >= _end)
                    throw new InvalidDataException("A position fetch left the leased prefix.");
                Interlocked.Add(ref _positionBytes, last - first + 1);
            }
            return base.SendAsync(request, ct);
        }
    }

    private static void WriteStage(StageDefinition stage, string directory)
    {
        var shape = stage.Config.Shape;
        var slices = WeightLayout.ForStage(shape, stage.Layers, stage.Workload.ReturnToEmbedding).Select(t =>
            new WeightSlice(t.Name, "model.safetensors", 0, t.Elements * 2, "F16", t.Dimensions)).ToArray();
        using var output = new BinaryWriter(File.Create(Path.Combine(directory, "model.safetensors")));
        output.Write(HubClient.CompactHeader(slices));
        foreach (var t in slices)
        {
            if (!shape.IsPositionTable(t.Name)) output.BaseStream.Seek(t.Length, SeekOrigin.Current);
            else for (int i = 0; i < t.Dimensions[0]; i++)
                for (int j = 0; j < shape.Width; j++) output.Write((Half)Pattern(i, j));
        }
        output.BaseStream.SetLength(output.BaseStream.Position);
    }

    private static void VerifyLoads(string target, StageDefinition definition, HubPhases host,
        WeightPhasePlan.RowPlan table, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        using var frozen = no_grad();
        var orders = new List<int>();
        using var staged = new PhasedWeights(target, definition, host.Capacity, (part, token) =>
        {
            orders.Add(part);
            host.LoadAsync(part, token).GetAwaiter().GetResult();
        });
        using var weights = new StageWeights(staged, definition, CPU, ct);
        string name = table.Tensor.Name;
        Require(weights.Optional(name) is null, "A streamed table was rematerialized at startup.");
        long before = host.Transfer.DownloadedBytes;
        int offset = definition.Config.CrossAttention?.PositionOffset ?? 0;
        var source = ones(1, 7, definition.Config.HiddenSize);
        foreach (int start in new[] { offset, table.Rows - 7 })
        {
            orders.Clear();
            Check(weights.AddPositions(source, name, start, ct), start);
            Require(orders.SequenceEqual(Enumerable.Range(table.First, table.Count)),
                "The set or order of fetched phases exposed a private position.");
        }
        orders.Clear();
        Invalid(() => weights.AddPositions(source, name, table.Rows - 6, ct));
        Require(orders.Count == 0, "The worker requested a row outside its public assignment.");
        int[] packed = [offset, offset + 1, offset + 2, offset, offset + 1, offset + 2, offset];
        var selected = weights.Lookup(name, packed, ct) ?? throw new InvalidDataException("A packed lookup bypassed phases.");
        Check((source + selected).narrow(1, 0, 3), offset);
        Check((source + selected).narrow(1, 3, 3), offset);
        Check((source + selected).narrow(1, 6, 1), offset);
        long bytes = host.Transfer.DownloadedBytes - before;
        Require(orders.SequenceEqual(Enumerable.Range(table.First, table.Count)) &&
            bytes == 3 * table.Rows * table.Stride && weights.Optional(name) is null,
            "The phased reader retained, skipped or over-fetched a position interval.");
        Console.WriteLine($"PASS {name} rows={table.Rows}/{table.SourceRows} " +
            $"phases={table.Count} bytes={bytes / 3}/{table.SourceRows * table.Stride} per lookup, fixed order.");
    }
}
