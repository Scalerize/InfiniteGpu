using System.Diagnostics;
using System.Runtime.Versioning;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Node;

namespace InfiniteGPU.LoraTests;

/// <summary>Compare identical stage boundaries with ordinary and replaceable private archives.
/// The same pinned range source serves both runs. No worker has direct access to the repository.</summary>
[SupportedOSPlatform("windows")]
internal static class IsolatedPhaseChecks
{
    private sealed record Outcome(PredictedToken[] Tokens, StepReport? Update, AdapterSnapshot? Checkpoint);

    private sealed class Rank(StageDefinition definition, long bytes, string root) : IDisposable
    {
        private readonly TensorCache _cache = new(root, bytes);
        private HubPhases? _groups;
        private long _fixed;
        internal long Peak { get; private set; }
        internal int Switches { get; private set; }
        internal long Downloaded { get; private set; }
        internal long WaitingTicks { get; private set; }
        internal long Assigned => PipelinePlanner.StoredBytes(definition.Config.Shape, definition.Workload, definition.Layers);

        internal async Task<DecoderSession> StartAsync(HubClient hub, HubRevision model, CancellationToken ct)
        {
            var options = DecoderStorageFixture.Settings(definition.Workload);
            options.MemoryCeilingMiB = checked((int)((definition.PeakBytes + 1048575) >> 20));
            options.Validate();
            var manifest = await _cache.ManifestAsync(hub, model, definition, ct);
            if (manifest.Weights.Sum(t => t.Slice.Length) != Assigned)
                throw new InvalidDataException("Stage layout and disk plan disagree.");
            return await DecoderSession.StartAsync(options, definition, async (folder, token) =>
            {
                if (!definition.Workload.PhaseWeights)
                {
                    var copy = await _cache.StageHubAsync(hub, manifest, definition.PeakBytes, folder, token);
                    Peak = Downloaded = copy.DownloadedBytes;
                    if (Peak != Assigned) throw new InvalidDataException("Missing reference weights.");
                    return new();
                }
                _groups = await _cache.OpenPhasesAsync(hub, manifest, definition.PeakBytes, folder, token);
                _fixed = Peak = _groups.Transfer.AssignedBytes;
                Downloaded = _groups.Transfer.DownloadedBytes;
                return new(Phases: new(_groups.Capacity, _groups.Count, ReplaceAsync));
            }, ct);
        }

        private async Task ReplaceAsync(int index, CancellationToken ct)
        {
            var host = _groups!;
            long before = host.Transfer.AssignedBytes;
            long start = Stopwatch.GetTimestamp();
            await host.LoadAsync(index, ct);
            WaitingTicks += Stopwatch.GetElapsedTime(start).Ticks;
            ++Switches;
            long amount = host.Transfer.AssignedBytes - before;
            Downloaded = host.Transfer.DownloadedBytes;
            long retained = new DirectoryInfo(root).EnumerateFiles("*.tensor").Sum(t => t.Length);
            Peak = Math.Max(Peak, checked(_fixed + amount + retained));
            if (Peak > bytes || amount <= 0 ||
                host.Transfer.DownloadedBytes + host.Transfer.ReusedBytes != host.Transfer.AssignedBytes)
                throw new InvalidDataException("Invalid group replacement or disk usage.");
        }

        public void Dispose() => _cache.Dispose();
    }

    internal static async Task RunAsync(string path, int ranks, bool training, long? spare, CancellationToken ct)
    {
        var fixture = File.Exists(path)
            ? new RepositoryFixture(new RepositoryFixture.Snapshot(RepositoryFixture.Repository, RepositoryFixture.Revision,
                Path.GetDirectoryName(Path.GetFullPath(path))!, name => name == Path.GetFileName(path)))
            : new RepositoryFixture(path);
        using var hub = new HubClient(fixture);
        var revision = await hub.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
        var config = revision.Config;
        var shape = config.Shape;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ranks);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ranks, shape.Layers);

        var request = new Workload(16, 8, AdapterRank: training ? 2 : 0, Frames: 2,
            ReturnToEmbedding: shape.Tied, SourceWeightBytes: config.SourceWeightBytes, InferenceOnly: !training)
            { StreamWeights = true, CheckpointActivations = training };
        bool rows = spare.HasValue;
        if (rows && !revision.HasNativeRows) throw new InvalidDataException("A contiguous checkpoint is required.");
        var phased = request with { PhaseWeights = true, SliceWeightRows = rows };
        var offers = Enumerable.Range(0, ranks).Select(rank =>
        {
            int from = rank * shape.Layers / ranks, to = (rank + 1) * shape.Layers / ranks;
            long bytes = checked(PipelinePlanner.DiskBytes(shape, phased, new(from, to - from)) + spare.GetValueOrDefault());
            return new WorkerOffer($"pc{rank}", 768L << 20, 12e9, 50e6, 0.003, false, CacheLimitBytes: bytes);
        }).ToArray();
        long total = PipelinePlanner.DiskBytes(shape, request, new(0, shape.Layers));
        if (total <= offers.Sum(o => o.CacheLimitBytes)) throw new InvalidDataException("A larger witness is required.");
        var route = PipelinePlanner.Fit(shape, request, offers, ranks,
            new(EstimatedInputTokens: 4) { AllowWeightPhases = true, AllowWeightRows = rows }, false, ct);
        if (!route.Workload.PhaseWeights || route.Workload.SliceWeightRows != rows ||
            route.Placement is not { Stages: var stages } || stages.Count != ranks)
            throw new InvalidDataException("The scheduler missed a feasible group plan.");
        Console.WriteLine($"Storage {total} B -> {offers.Sum(o => o.CacheLimitBytes)} B across {ranks} workers. " +
            $"Layers {string.Join('+', stages.Select(s => s.Layers.Count))}.");
        var reference = await RunAsync(route.Workload with { PhaseWeights = false, SliceWeightRows = false });
        var partial = await RunAsync(route.Workload);
        if (!reference.Tokens.SequenceEqual(partial.Tokens) || reference.Update != partial.Update ||
            reference.Checkpoint != null && (partial.Checkpoint?.Version != reference.Checkpoint.Version ||
                !reference.Checkpoint.Stages.Zip(partial.Checkpoint.Stages, (a, b) => a.SequenceEqual(b)).All(same => same)))
            throw new InvalidDataException("A group replacement changed the prediction or the adapter.");
        Console.WriteLine($"PASS {Path.GetFileName(path)}, training={training}, exact IDs, scores and adapter.");

        async Task<Outcome> RunAsync(Workload work)
        {
            var temp = Directory.CreateTempSubdirectory("InfiniteGPU-IsolatedPhases-");
            var workers = new List<Rank>();
            var sessions = new List<DecoderSession>();
            DecoderPipeline? pipeline = null;
            try
            {
                var timer = Stopwatch.StartNew();
                foreach (var stage in stages)
                {
                    var definition = new StageDefinition(config, work, stage.Layers);
                    var offer = offers.Single(o => o.Id == stage.Worker);
                    long bytes = PipelinePlanner.ReserveDisk(shape, work, stage.Layers, offer.CacheLimitBytes);
                    var worker = new Rank(definition, bytes, temp.CreateSubdirectory(stage.Worker).FullName);
                    workers.Add(worker);
                    sessions.Add(await worker.StartAsync(hub, revision, ct));
                }
                if (sessions.Select(s => s.ProcessId).Distinct().Count() != ranks)
                    throw new InvalidDataException("Expected independent workers.");
                double startup = timer.Elapsed.TotalSeconds;
                long initialWait = workers.Sum(s => s.WaitingTicks);
                timer.Restart();
                pipeline = new DecoderPipeline(sessions.Select(s => s.OwnedStage()).ToArray());
                StepReport? update = null;
                AdapterSnapshot? snapshot = null;
                if (training)
                {
                    update = await pipeline.TrainBatchAsync([[1, 2, 3, 5], [6, 2, 4], [10, 4, 3, 12]], .01, 1e6, ct);
                    snapshot = await pipeline.SnapshotAsync(ct);
                    await pipeline.RestoreAsync(snapshot, ct);
                }
                var tokens = new List<PredictedToken>();
                await foreach (var token in pipeline.GenerateAsync([1, 6, 7, 8], 2, ct: ct)) tokens.Add(token);
                long elapsed = timer.Elapsed.Ticks;
                var stats = await Task.WhenAll(sessions.Select(s => s.StatisticsAsync(ct)));
                long active = stats.Sum(s => s.ActiveTicks);
                long waiting = workers.Sum(s => s.WaitingTicks) - initialWait;
                if (workers.Sum(s => s.Assigned) != total || work.PhaseWeights &&
                    (workers.Sum(s => s.Switches) < 2 || workers.Sum(s => s.Peak) > offers.Sum(o => o.CacheLimitBytes)))
                    throw new InvalidDataException("Incorrect storage or phase accounting.");
                if (!training && active + waiting > elapsed + TimeSpan.TicksPerMillisecond * ranks)
                    throw new InvalidDataException("Downloads were counted as decoder execution.");
                Console.WriteLine($"phased={work.PhaseWeights} {string.Join(' ', tokens)} {update}, " +
                    $"startup {startup:F3}s, run {TimeSpan.FromTicks(elapsed).TotalSeconds:F3}s, " +
                    $"compute {TimeSpan.FromTicks(active).TotalSeconds:F3}s, IO {TimeSpan.FromTicks(waiting).TotalSeconds:F3}s, " +
                    $"peak {string.Join('/', sessions.Select(s => s.PeakBytes))} B, weights {workers.Sum(w => w.Peak)} B, " +
                    $"read {workers.Sum(w => w.Downloaded)} B in {workers.Sum(w => w.Switches)} replacements.");
                return new(tokens.ToArray(), update, snapshot);
            }
            finally
            {
                if (pipeline != null) await pipeline.DisposeAsync();
                else foreach (var session in sessions) await session.DisposeAsync();
                foreach (var worker in workers) worker.Dispose();
                temp.Delete(true);
            }
        }
    }
}
