using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using static TorchSharp.torch;

internal static partial class TransferAudit
{
    /// <summary>Invoking without arguments exercises the entire deterministic image-to-PLY path. A supplied
    /// checkpoint is inspected only, unless --verify requests a streaming comparison or --run
    /// selects resumable execution. No mode performs network I/O or runs downloaded code.</summary>
    internal static async Task VerifySpatialAsync(string[] args, CancellationToken ct)
    {
        if (args is ["--projections", var source, var layer])
        {
            SpatialProjectionChecks.Verify(source, int.Parse(layer, CultureInfo.InvariantCulture), ct);
            return;
        }
        if (args is ["--reads", var recording, var stage, var mode, .. var tile] && tile.Length <= 1)
        {
            SpatialReadChecks.Verify(recording, int.Parse(stage, CultureInfo.InvariantCulture), mode, ct,
                tile.Length == 0 ? null : int.Parse(tile[0], CultureInfo.InvariantCulture));
            return;
        }
        if (args is [_, _, _, _, "--run", ..] or ["--run-fixture", ..])
        {
            await RunSpatialAsync(args, ct);
            return;
        }
        bool simulate = args.Length == 0;
        bool verify = args is [.., "--verify"];
        if (verify) args = args[..^1];
        if (!simulate && args.Length is not (4 or 5))
            throw new ArgumentException("Expected spatial-audit [settings models-folder owner/model revision [stages] [--verify]].");
        int? stages = args.Length == 5 ? int.Parse(args[4], CultureInfo.InvariantCulture) : null;
        if (stages is <= 0) throw new ArgumentOutOfRangeException(nameof(args));
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-SpatialAudit-");
        try
        {
            long tensors = simulate ? Tensor.TotalCount : 0;
            var fixture = simulate ? SpatialRepositoryFixture.Create(work) :
                SpatialRepositoryFixture.Read(args[0], args[1], args[2], args[3]);
            if (simulate) await VerifyMissingPinAsync(fixture, ct);
            var handler = new RepositoryFixture(fixture.Main, fixture.Components);
            var observer = new Observer("/", handler);
            using var hub = new HubClient(observer);
            var watch = Stopwatch.StartNew();
            var bundle = await hub.MeasureAsync(await hub.InspectAsync(fixture.Model, fixture.Main.Revision, ct, fixture.Policy),
                fixture.Policy, ct);
            var audit = new SpatialAudit(work, hub, observer, handler, bundle, fixture);
            await audit.RunAsync(stages, simulate, verify || simulate, ct);
            if (simulate && Tensor.TotalCount != tensors) throw new InvalidOperationException("The geometry worker retained tensors.");
            Console.WriteLine($"PASS {fixture.Model}@{fixture.Main.Revision} in {watch.Elapsed.TotalSeconds:F3}s.");
        }
        finally { work.Delete(true); }
    }

    private static async Task VerifyMissingPinAsync(SpatialRepositoryFixture fixture, CancellationToken ct)
    {
        using var hub = new HubClient(new RepositoryFixture(fixture.Main, fixture.Components));
        try { await hub.InspectAsync(fixture.Model, fixture.Main.Revision, ct, fixture.Policy with { PinnedComponents = null }); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("A composite model was accepted without a server pin.");
    }

    private sealed partial class SpatialAudit(DirectoryInfo work, HubClient hub, Observer observer, RepositoryFixture handler,
        PipelineBundle bundle, SpatialRepositoryFixture fixture)
    {
        private readonly PipelineNetwork _network = bundle.Network ?? throw new InvalidDataException("Missing network.");
        private readonly PipelineLayout _layout = bundle.Layout ?? throw new InvalidDataException("Missing layout.");
        private readonly PipelineRuntimeLimits _limits = fixture.Limits;
        private readonly PipelineJob _job = new(bundle.Repository, bundle.Revision, "image-to-3d", bundle.Bytes,
            [], [], 1, PipelineBundle.Runtime, fixture.Limits);
        private readonly Dictionary<string, PipelineFile> _sources = Resolve(bundle);

        private static Dictionary<string, PipelineFile> Resolve(PipelineBundle bundle)
        {
            var root = HubLocation.Parse(bundle.Repository);
            var sources = bundle.Files.Where(HubClient.IsCheckpointSource).ToDictionary(f => f.Name, f =>
            {
                var address = f.Component?.Address ?? root.Resolve(bundle.Revision, f.Remote);
                return f with { Remote = Uri.UnescapeDataString(address.AbsolutePath[1..]) };
            }, StringComparer.Ordinal);
            if (sources.Count != 3 || sources.Values.Count(f => f.Component != null) != 2)
                throw new InvalidDataException("Expected the generator and two pinned component files.");
            return sources;
        }

        internal async Task RunAsync(int? stages, bool simulate, bool verify, CancellationToken ct)
        {
            var model = _network.Spatial ?? throw new InvalidDataException("Expected a composite geometry model.");
            var weights = bundle.Index!.Select(t => t with { File = _sources[t.File].Remote }).ToArray();
            long headers = observer.Validate(weights, [], _sources.Values);
            var whole = new LayerRange(0, model.Blocks);
            var selected = weights.Where(t => _network.Includes(t.Name, whole)).ToArray();
            long payload = selected.Sum(t => t.Length);
            if (payload == 0 || _layout.Blocks.Sum(b => b.Transfer) != payload ||
                selected.DistinctBy(t => (t.File, t.Offset)).Count() != selected.Length)
                throw new InvalidDataException("Inconsistent storage ownership.");
            Console.WriteLine($"{bundle.Architecture} {model.Image.Blocks}+{model.Generator.BlockCount}+{model.Decoder.BlockCount} blocks, " +
                $"{selected.Length}/{weights.Length} tensors, {payload} assigned bytes. Inspection {headers} bytes, zero weight bytes.");

            var scratch = model.Workspace(_limits.PrefillChunkTokens, _limits.MaxOutputMiB, _limits.MaxImagePixels, 0);
            if (selected.Any(t => _network.Includes(t.Name, new(0, 1)) && ProjectionTiles.ResidentBytes(t) > 0))
                throw new InvalidDataException("An image input projection could leave the resident set.");
            if (simulate)
            {
                const int sourcePixels = 1 << 20;
                long resident = _layout.Blocks[0].Resident;
                var before = model.Workspace(_limits.PrefillChunkTokens, _limits.MaxOutputMiB, sourcePixels, 0);
                var deferred = model.Workspace(_limits.PrefillChunkTokens, _limits.MaxOutputMiB, sourcePixels, 0, resident);
                var minimal = model.Workspace(_limits.PrefillChunkTokens, _limits.MaxOutputMiB, 0, 0, resident);
                if (resident <= 0 || before[0] != deferred[0] + resident ||
                    !before.AsSpan(1).SequenceEqual(deferred.AsSpan(1)) ||
                    minimal[0] != model.Workspace(_limits.PrefillChunkTokens, _limits.MaxOutputMiB, 0, 0)[0])
                    throw new InvalidDataException("The deferred image budget omitted live tensors.");
            }
            byte[]? reference = null;
            if (simulate)
            {
                var folder = work.CreateSubdirectory("model");
                await StageAsync(folder, whole, weights, selected, true, ct);
                var reply = PipelineRunner.Run(work.FullName, new(1, new(_job, [])), ct);
                string output = Path.Combine(work.FullName, "result.bin");
                reference = await File.ReadAllBytesAsync(output, ct);
                if (reply.Format != "ply" || !reference.AsSpan().StartsWith("ply\nformat binary_little_endian 1.0\n"u8) ||
                    reference.Length <= model.Decoder.VertexHeader(0).Length)
                    throw new InvalidDataException("Missing Gaussian points.");
                Console.WriteLine($"Whole inference {reply.Seconds:F4}s, {reference.Length} PLY bytes.");
                File.Delete(output);
                folder.Delete(true);
            }
            var plan = PipelinePlanner.PlaceBlocks(_layout, 0, long.MaxValue, stages ?? model.Blocks, model.Blocks, scratch);
            await CheckPlanAsync(plan, weights, selected, reference, verify, ct);
            if (simulate)
            {
                // A short plan also exercises direct tensor handoffs inside a lease spanning two components.
                var mixed = PipelinePlanner.PlaceBlocks(_layout, 0, long.MaxValue, 3, model.Blocks, scratch);
                await CheckPlanAsync(mixed, weights, selected, reference, true, ct);
                await CheckPlanAsync(mixed, weights, selected, reference, true, ct, stream: true);
                // Force the transition from joint attention through the velocity head
                // and voxel tower into the first volumetric convolution in one lease.
                int first = model.Image.Blocks + 1;
                int end = model.DecoderStart + model.Decoder.VoxelBlocks + 1;
                BlockStage Stage(int a, int b)
                {
                    var blocks = _layout.Blocks[a..b];
                    return new(new(a, b - a), blocks.Sum(w => w.Resident) + scratch[a..b].Max() + _layout.MetadataBytes,
                        blocks.Sum(w => w.Transfer) + _layout.MetadataBytes);
                }
                BlockStage[] sequential = [Stage(0, first), Stage(first, end), Stage(end, model.Blocks)];
                await CheckPlanAsync(sequential, weights, selected, reference, true, ct);
                await CheckPlanAsync(sequential, weights, selected, reference, true, ct, stream: true);
                await VerifyResumeAsync(reference!, ct);
            }
        }

        private async Task CheckPlanAsync(BlockStage[] plan, WeightSlice[] weights, WeightSlice[] selected,
            byte[]? reference, bool verify, CancellationToken ct, bool stream = false)
        {
            var model = _network.Spatial!;
            var assignments = plan.Select(s => new PipelineStage(s.Range.Start, s.Range.Count, s.MemoryBytes, s.DownloadBytes)
                { StreamFromBytes = stream ? 1 : 0 }).ToArray();
            var job = stream ? _job with { Limits = _limits with { PrefillChunkTokens = 1 } } : _job;
            string output = Path.Combine(work.FullName, "result.bin");
            var owners = new HashSet<string>(StringComparer.Ordinal);
            long downloaded = 0, transferred = 0;
            double seconds = 0;
            for (int i = 0; i < plan.Length; ++i)
            {
                var step = plan[i];
                var range = step.Range;
                var expected = selected.Where(t => _network.Includes(t.Name, range)).ToArray();
                long bytes = expected.Sum(t => t.Length);
                long bound = model.TransferBytes(range.End - 1, _limits.MaxOutputMiB);
                if (bytes <= 0 || bytes + _layout.MetadataBytes != step.DownloadBytes ||
                    expected.Any(t => !owners.Add(t.Name))) throw new InvalidDataException("Invalid block assignment.");
                Console.WriteLine($"blocks {range.Start}+{range.Count} {bytes} weight bytes, {step.MemoryBytes} model + scratch, {bound} max activation.");
                if (!verify) continue;
                var folder = work.CreateSubdirectory("model");
                downloaded += await StageAsync(folder, range, weights, expected, reference is not null, ct, cached: stream);
                if (reference is not null)
                {
                    var reply = PipelineRunner.Run(work.FullName, new(1, new(job, [], new(assignments, i))), ct);
                    seconds += reply.Seconds;
                    if (i + 1 == plan.Length)
                    {
                        var actual = await File.ReadAllBytesAsync(output, ct);
                        if (reply.Format != "ply") throw new InvalidDataException("Missing PLY reply.");
                        Compare(reference, actual);
                        File.Delete(output);
                        File.Delete(Path.Combine(work.FullName, "input.activation"));
                    }
                    else
                    {
                        long length = new FileInfo(output).Length;
                        if (reply.Format != "igpa" || length < 1 || length > bound || length > (long)_limits.MaxActivationMiB << 20)
                            throw new InvalidDataException($"Invalid activation after block {range.End - 1}, got {length}, bound {bound}.");
                        transferred += length;
                        File.Move(output, Path.Combine(work.FullName, "input.activation"), true);
                    }
                }
                folder.Delete(true);
            }
            if (owners.Count != selected.Length) throw new InvalidDataException("Unassigned geometry tensor.");
            Console.WriteLine($"{plan.Length} stages, stream {stream}, {plan.Max(p => p.MemoryBytes)} peak model + scratch bytes excluding runtime.");
            if (verify) Console.WriteLine($"{downloaded} HTTP weight-file bytes. Every staged tensor identical, no unassigned reads.");
            if (reference is not null) Console.WriteLine($"{transferred} activation bytes, {seconds:F4}s cumulative staged inference. Warm cache fetched zero bytes.");
        }

        private static void Compare(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
        {
            ReadOnlySpan<byte> marker = "end_header\n"u8;
            int start = expected.IndexOf(marker) + marker.Length;
            if (start < marker.Length || actual.Length != expected.Length || !actual[..start].SequenceEqual(expected[..start]))
                throw new InvalidDataException($"PLY geometry changed, got {actual.Length} bytes, expected {expected.Length}.");
            var first = MemoryMarshal.Cast<byte, float>(expected[start..]);
            var second = MemoryMarshal.Cast<byte, float>(actual[start..]);
            float error = 0;
            for (int i = 0; i < first.Length; ++i) error = Math.Max(error, Math.Abs(first[i] - second[i]));
            // Compaction changes weight alignment. Matmul vectorization may round differently in FP32.
            if (!float.IsFinite(error) || error > 1e-5f)
                throw new InvalidDataException($"Partitioning changed Gaussian output by {error:E4}.");
            Console.WriteLine($"Same PLY header and vertex count, maximum absolute difference {error:E4}.");
        }

        private async Task<long> StageAsync(DirectoryInfo folder, LayerRange range, WeightSlice[] weights,
            WeightSlice[] expected, bool checkCache, CancellationToken ct, bool cached = false)
        {
            Task<long> Materialize() => TensorCache.StagePipelineAsync(Path.Combine(work.FullName, "cache"),
                checkCache ? checked(bundle.Bytes * 4) : 0, bundle, range, folder.FullName,
                token => hub.MaterializeAsync(bundle, range, fixture.Policy, folder.FullName, token), ct);
            long materialized = await Materialize();
            if (cached && (materialized != 0 || !observer.Empty))
                throw new InvalidDataException("Changing the projection strategy invalidated the weight cache.");
            long bytes = cached ? 0 : observer.Validate(weights, expected, _sources.Values);
            if (checkCache)
            {
                folder.Delete(true);
                folder.Create();
                if (await Materialize() != 0 || !observer.Empty)
                    throw new InvalidDataException("A verified composite stage was downloaded again.");
            }
            if (folder.EnumerateFiles().Any(f => f.Name is not ("config.json" or "model.safetensors")))
                throw new InvalidDataException("Unexpected file in staged geometry model.");
            VerifyArchive(new SafeTensorArchive(folder.FullName), expected.Select(t =>
                t with { File = handler.LocalPath(t.File) }).ToArray(), "");
            return bytes;
        }
    }
}
