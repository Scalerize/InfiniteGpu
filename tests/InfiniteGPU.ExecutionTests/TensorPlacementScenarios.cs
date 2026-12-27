using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.ExecutionTests;

internal static partial class TensorPlacementScenarios
{
    private const long GB = 1_000_000_000;
    internal static void Verify()
    {
        // Decimal GB, after the provider's own safety and concurrency limits. No giant arrays.
        var m = new TransformerShape(1, 49152, 111630, 384, 96, 128, 256, 4096, true, false, 10000, 1e-5);
        var job = new Workload(1024, 32, ReturnToEmbedding: true, SourceWeightBytes: 4, Frames: 16);
        var policy = new PlacementOptions(128, 32) { AllowTensorSlices = true };
        var offers = new[] { Device(1, 30), Device(2, 30), Device(3, 10), Device(4, 30) };
        Require(m.BlockElements * 4 is > 89 * GB and < 91 * GB);
        var original = PipelinePlanner.Fit(m, job, offers, 0, policy with { AllowTensorSlices = false }, false, default);
        Require(original.Workload.StreamWeights);
        var plan = Fit();
        Require(plan is { Placement.Stages.Count: 4, Workload.StreamWeights: false });
        var ranks = plan.Placement!.Stages;
        Require(PipelinePlanner.Plan(m, job, offers, options: policy).Stages.SequenceEqual(ranks));
        var layers = ranks.Select(s => s.Layers).ToArray();
        TensorSlice.ValidateGroup(m, job, layers);
        Require(ranks.Select(s => s.Worker).Distinct().Count() == 4);
        Require(Math.Abs(layers.Sum(l => l.Slice!.Fraction(m)) - 1) < 1e-20m);
        foreach (var rank in ranks)
        {
            var offer = offers.Single(o => o.Id == rank.Worker);
            Require(rank.PeakBytes == PipelinePlanner.EstimateBytes(m, plan.Workload, rank.Layers));
            Require(rank.PeakBytes <= offer.MemoryBytes);
            Require(PipelinePlanner.DiskBytes(m, job, rank.Layers) <= offer.CacheLimitBytes);
            Require(PipelinePlanner.StoredBytes(m, job, rank.Layers) ==
                WeightLayout.ForStage(m, rank.Layers, true).Sum(t => t.StorageBytes(4)));
        }
        Require(PipelinePlanner.Fit(m, job, [Device(5, 120), .. offers], 0, policy, false, default)
            .Placement!.Stages is [{ Layers.Slice: null }]);
        Require(PipelinePlanner.Fit(m, job, offers, 4, policy, false, default).Placement!.Stages.Count == 4);
        Require(PipelinePlanner.Fit(m, job, offers.Select(o => o with { SupportsTensorSlices = false }).ToArray(),
            4, policy, false, default).Placement == null);
        Require(PipelinePlanner.Fit(m, job, offers, 4, policy with { SharedMemoryBytes = 1 }, false, default)
            .Placement == null);
        var queued = PipelinePlanner.WaitingStages(m, job, [], 4, 8);
        TensorSlice.ValidateGroup(m, job, queued.Select(s => s.Layers).ToArray());
        Reject(() => TensorSlice.ValidateGroup(m, job, layers[..^1]));
        var bad = layers.ToArray();
        bad[1] = bad[1] with { Slice = bad[1].Slice! with { FirstNeuron = 0 } };
        Reject(() => TensorSlice.ValidateGroup(m, job, bad));
        Reject(() => TensorSlice.ValidateGroup(m, job with { AdapterRank = 2 }, layers));
        var adapted = job with { AdapterRank = 16, InferenceOnly = true, SpoolAdapter = true };
        var resumed = PipelinePlanner.Fit(m, adapted, offers, 4, policy, false, default);
        Require(resumed.Placement is { Stages.Count: 4 } && resumed.Workload == adapted);
        TensorSlice.ValidateGroup(m, resumed.Workload, resumed.Placement!.Stages.Select(s => s.Layers).ToArray());
        Reject(() => (layers[1].Slice! with { FirstKeyValueHead = 0 }).Validate(m));
        var many = Enumerable.Range(0, 128).Select(i => Device(i, 1 + i % 4)).ToArray();
        var pool = PipelinePlanner.Fit(m, job, many, 0, policy, false, default);
        Require(pool.Placement != null && !pool.Workload.StreamWeights);
        CheckProviderMargins(m, job, policy);
        CheckHeterogeneousPlacement();
        CheckLongContext();
        CheckDirectRoutes();
        CheckLatentProtocol();
        CheckVocabularies();
        CheckReceipts();
        CheckTensorTraining();
        CheckRoutedAttention();
        CheckConditionalReceipts();
        CheckSelectiveReceipts();
        CheckIndexedReceipts();
        Console.WriteLine($"PASS tensor placement {m.BlockElements * 4d / GB:F3} GB over " +
            string.Join(", ", ranks.Select(p => $"{p.PeakBytes / (double)GB:F3} GB on {p.Worker}")));
        Measure("4 offers", Fit);
        Measure("128 offers", () => PipelinePlanner.Fit(m, job, many, 0, policy, false, default));
        PlacementAttempt Fit() => PipelinePlanner.Fit(m, job, offers, 0, policy, false, default);
    }

    private static void CheckLatentProtocol()
    {
        var config = new DecoderConfig
        {
            ModelType = "latent_attention", HiddenSize = 64, IntermediateSize = 192, NumHiddenLayers = 2,
            NumAttentionHeads = 2, NumKeyValueHeads = 2, HeadDim = 32, MaxPositionEmbeddings = 64,
            VocabSize = 128, TieWordEmbeddings = true, Latent = new(24, 16, 24, 8, 16, true, null, "ff", false, null),
            RopeScaling = JsonSerializer.SerializeToElement(new
            {
                type = "yarn", factor = 40, original_max_position_embeddings = 8, mscale = 1, mscale_all_dim = .707
            })
        };
        var codes = WeightLayout.ForStage(config.Shape, new(0, 2), false).Select(_ => (byte)GgmlType.F32);
        config = config with { Storage = new(codes.ToArray(), false, false) };
        var revision = new HubRevision("test/model", new string('b', 40), false, config);
        var legacy = Device(1, 10) with { SupportsTensorSlices = false };
        var modern = Device(2, 1);
        var work = new Workload(32, 4, ReturnToEmbedding: true, SourceWeightBytes: 4);
        PlacementAttempt Place(WorkerOffer[] offers) => DecoderPlacement.Fit(revision, work, offers, 1,
            new(2, 5), false, new() { OfferLimit = 1, FrameMiB = 1 }, null, default);
        Require(config.Shape.RequiresTensorProtocol && Place([legacy]).Placement == null);
        var plan = Place([legacy, modern]).Placement!;
        Require(plan.Stages is [{ Layers.Slice: null, Worker: "pc2" }]);
        var job = new ClusterJob(Guid.NewGuid(), revision, work, [plan.Stages[0].Layers], 1, 0, 0, 0, 1 << 20);
        var stage = LanguageStages.Describe(revision, work, plan.Stages, [modern]).Single();
        var key = LanguageStages.Create(job, stage, null, DateTime.UnixEpoch).OnnxModelBlobUri;
        Require(key == LanguageStageDto.TensorLayerKey(revision.Repository, revision.Commit, 0, 2));
        var profile = new WorkerProfile(Guid.NewGuid(), GB, GB, GB, GB, null, null, null, key, true);
        var cached = profile.ToOffer(LanguageStageDto.CacheRoot(revision.Repository, revision.Commit), 2);
        Require(cached.CachedRange == new LayerRange(0, 2) && cached.CachedTensor == null);
        var current = cached with { SupportsTensorTraining = true };
        WorkerOffer[] fleet = [legacy, cached, current];
        Require(DecoderPlacement.MinimumProtocol(config.Shape, work, false) == 4 &&
            DecoderPlacement.Online(config.Shape, work, fleet, false) == 2);
        var adapter = work with { AdapterRank = 2, TrainingOnly = true };
        Require(DecoderPlacement.MinimumProtocol(config.Shape, adapter, false) == 5 &&
            DecoderPlacement.Online(config.Shape, adapter, fleet, false) == 1);
        // A protocol match never supplies a missing derivative.
        try
        {
            adapter.Validate(config.Shape);
            throw new InvalidOperationException("Latent attention incorrectly accepted adapter training.");
        }
        catch (NotSupportedException) { }
        Console.WriteLine("PASS latent YaRN requires a modern worker even for a whole-layer cache hit.");
    }

    private static void CheckDirectRoutes()
    {
        var config = new DecoderConfig
        {
            ModelType = "llama", HiddenSize = 64, IntermediateSize = 96, NumHiddenLayers = 1,
            NumAttentionHeads = 4, NumKeyValueHeads = 2, VocabSize = 1024, MaxPositionEmbeddings = 512
        };
        var revision = new HubRevision("test/model", new string('d', 40), false, config);
        var work = new Workload(512, 16, Frames: 128, SourceWeightBytes: 4);
        var routing = new PlacementOptions(4, 200);
        var policy = new LanguageOptions { MaxRelayMiB = 0, MaxHourlyRelayMiB = 1, FrameMiB = 1 };
        var a = Device(1, 1) with { CacheLimitBytes = 510L << 10, DirectLanguage = false };
        var b = a with { Id = "pc2" };
        var c = a with { Id = "pc3", DirectLanguage = true, RoundTripSeconds = 0.25 };
        var d = c with { Id = "pc4" };
        var old = new[] { a with { SupportsTensorSlices = false }, b with { SupportsTensorSlices = false } };
        var limited = new LanguageOptions { FrameMiB = 1, MaxRelayMiB = 2, MaxHourlyRelayMiB = 2, OfferLimit = 2 };
        Require(DecoderPlacement.Fit(revision, work, [a, b], 2, routing, false, policy,
            (_, _) => true, default).Placement == null);
        var upgrade = DecoderPlacement.Fit(revision, work, [.. old, c, d], 2, routing, false, limited, null, default);
        Require(upgrade.Placement is { Stages.Count: 2 } &&
            upgrade.Placement.Stages.All(s => s.Layers.Slice != null && s.Worker is "pc3" or "pc4"));
        // A successful previous connection cannot override the current opt-out.
        foreach (bool history in new[] { false, true })
        {
            var result = DecoderPlacement.Fit(revision, work, [a, b, c, d], 2, routing, false, policy,
                history ? (first, last) => first == a.Id && last == b.Id : null, default);
            Require(result.Placement is { Stages.Count: 2 } &&
                result.Placement.Stages.All(s => s.Layers.Slice != null && s.Worker is "pc3" or "pc4"));
        }
    }

    private static void CheckLongContext()
    {
        var model = new TransformerShape(1, 1024, 2048, 8, 8, 128, 4096, 262144, true, false, 10000, 1e-5);
        var options = new PlacementOptions(2, 1024) { AllowTensorSlices = true };
        var job = new Workload(model.Context, 32, ReturnToEmbedding: true, RuntimeBytes: 32L << 20);
        var pair = new[] { Device(1, 1) with { MemoryBytes = 128L << 20 },
            Device(2, 1) with { MemoryBytes = 128L << 20 } };
        var attempt = PipelinePlanner.Fit(model, job, pair, 2, options, false, default);
        Require(attempt is { Placement.Stages.Count: 2, Workload.AttentionPageTokens: > 0 });
        var stages = attempt.Placement!.Stages;
        Require(stages.Sum(s => PipelinePlanner.AttentionFileBytes(model, attempt.Workload, s.Layers)) ==
            2L * model.Context * model.KeyValueWidth * job.WeightBytes);
        Require(stages.All(s => s.PeakBytes <= pair[0].MemoryBytes));
        var tight = pair.Select(w => w with { CacheLimitBytes = 1L << 30 }).ToArray();
        Require(PipelinePlanner.Fit(model, job, tight, 2, options, false, default).Placement == null);
    }

    private static void CheckProviderMargins(TransformerShape model, Workload job, PlacementOptions options)
    {
        // Available RAM before applying the existing safety margin. Of 100 GB, 80 GB are
        // schedulable. Exercise the local disk fallback without reducing context or precision.
        var offers = new[] { 30, 30, 30, 10 }.Select(gb => new WorkerProfile(Guid.NewGuid(),
            gb * GB, 250 * GB, gb * GB, 45 * GB, gb, 2000, 3, null, true).ToOffer("", 1)).ToArray();
        Require(offers.Sum(o => o.MemoryBytes) == 80 * GB);
        var plan = PipelinePlanner.Fit(model, job, offers, 0, options, false, default);
        Require(plan is { Placement.Stages.Count: >= 3, Workload.StreamWeights: true });
        var parts = plan.Placement!.Stages;
        TensorSlice.ValidateGroup(model, plan.Workload, parts.Select(s => s.Layers).ToArray());
        Require(parts.All(s => s.Layers.Slice != null) && plan.Workload.WeightBytes == job.WeightBytes &&
            plan.Workload.ContextTokens == job.ContextTokens);
        foreach (var s in parts)
        {
            var provider = offers.Single(o => o.Id == s.Worker);
            Require(s.PeakBytes <= provider.MemoryBytes && s.PeakBytes ==
                PipelinePlanner.EstimateBytes(model, plan.Workload, s.Layers));
            Require(PipelinePlanner.DiskBytes(model, plan.Workload, s.Layers) <= provider.CacheLimitBytes);
        }
        Console.WriteLine($"PASS 100 GB before safety margins, 80 GB usable, {parts.Count} providers, " +
            $"{parts.Sum(s => s.PeakBytes) / (double)GB:F3} GB planned, exact tiled weights.");
    }

    private static void CheckHeterogeneousPlacement()
    {
        var m = new TransformerShape(1, 8192, 3072, 64, 64, 128, 4096, 4096, true, false, 10000, 1e-5);
        var job = new Workload(64, 4, Frames: 32, ReturnToEmbedding: true, RuntimeBytes: 16L << 20);
        var options = new PlacementOptions(8, 8) { AllowTensorSlices = true };
        var pair = new[] { Device(1, 2) with { MemoryBytes = 1350L << 20 },
            Device(2, 1) with { MemoryBytes = 415L << 20 } };
        var attempt = PipelinePlanner.Fit(m, job, pair, 2, options, false, default);
        var stages = attempt.Placement!.Stages;
        Require(!attempt.Workload.StreamWeights && stages.Count == 2);
        Require(stages[0].Layers.Slice!.Heads > 32 && stages[1].Layers.Slice!.Heads < 32);
        var waiting = PipelinePlanner.WaitingStages(m, job, pair, 2, 8);
        Require(waiting[1].PeakBytes > pair[1].MemoryBytes);
        var warm = stages.Select(stage =>
        {
            var s = stage.Layers.Slice!;
            var p = pair.Single(device => device.Id == stage.Worker);
            return p with { Cached = false, LinkBytesPerSecond = 1e6,
                CachedTensor = new(s.Index == 0, s.FirstHead, s.Heads, s.FirstNeuron, s.Neurons) };
        }).Reverse().ToArray();
        var cached = PipelinePlanner.Fit(m, job, warm, 2, options, false, default);
        Require(cached.Placement!.Stages.Select(s => s.Layers).SequenceEqual(stages.Select(s => s.Layers)));
        Require(cached.Placement.ProjectedSeconds < 100);
        var slow = pair.Select(device => device with { RoundTripSeconds = 8, LinkBytesPerSecond = 1e6 }).ToArray();
        var local = PipelinePlanner.Fit(m, job, slow, 0, options, false, default);
        Require(local.Placement!.Stages is [{ Layers.Slice: null }] && local.Workload.StreamWeights);
        // The network has enough private cache but only part of the projections fit in RAM.
        var stream = pair.Select(device => device with { MemoryBytes = 490L << 20 }).ToArray();
        var partial = PipelinePlanner.Fit(m, job, stream, 2, options, false, default);
        Require(partial.Workload.StreamWeights && partial.Placement!.Stages.Any(s => s.Layers.SliceRetention != null));
        foreach (var s in partial.Placement!.Stages)
            Require(s.PeakBytes == PipelinePlanner.EstimateBytes(m, partial.Workload, s.Layers) &&
                s.PeakBytes <= stream.First(d => d.Id == s.Worker).MemoryBytes);
    }

    private static void CheckVocabularies()
    {
        foreach (bool tied in new[] { true, false })
        {
            var shape = new TransformerShape(1, 1024, 1024, 1, 1, 1024, 300000, 256, tied, false, 10000, 1e-5);
            var job = new Workload(64, 4, Frames: 16, ReturnToEmbedding: tied, SourceWeightBytes: 4);
            var devices = Enumerable.Range(1, 3).Select(i => Device(i, 1) with { MemoryBytes = 720L << 20 }).ToArray();
            var result = PipelinePlanner.Fit(shape, job, devices, 3, new(3, 5) { AllowTensorSlices = true }, false, default);
            Require(result is { Placement.Stages.Count: 3, Workload.StreamWeights: false });
            var parts = result.Placement!.Stages.Select(s => s.Layers).ToArray();
            TensorSlice.ValidateGroup(shape, job, parts);
            Require(parts[0].Slice is { Heads: 1, TokenCount: > 0 } &&
                parts.Skip(1).All(p => p.Slice is { Heads: 0, TokenCount: > 0 }));
            Require(parts.Sum(p => p.Slice!.TokenCount) == shape.Vocabulary);
            foreach (var p in parts)
            {
                var stored = WeightLayout.ForStage(shape, p, tied).Sum(t => t.StorageBytes(4));
                Require(PipelinePlanner.StoredBytes(shape, job, p) == stored);
                var s = p.Slice!;
                string key = LanguageStageDto.TensorKey("test/weights", "abc", s.Index == 0,
                    s.FirstHead, s.Heads, s.FirstNeuron, s.Neurons, s.FirstToken, s.TokenCount);
                var profile = new WorkerProfile(Guid.NewGuid(), GB, GB, GB, GB, null, null, null, key, true);
                var cached = profile.ToOffer(LanguageStageDto.CacheRoot("test/weights", "abc"), 1);
                Require(cached.CachedTensor == new CachedTensor(s.Index == 0, s.FirstHead, s.Heads,
                    s.FirstNeuron, s.Neurons, s.FirstToken, s.TokenCount) && cached.CachedRange == null);
            }
            parts[1] = parts[1] with { Slice = parts[1].Slice! with { FirstToken = 2 } };
            Reject(() => TensorSlice.ValidateGroup(shape, job, parts));
        }
    }

    private static WorkerOffer Device(int i, int gb) =>
        new($"pc{i}", gb * GB, gb * 1e9, 250e6, 0.003, CacheLimitBytes: 100 * GB) { SupportsTensorSlices = true };

    private static void Measure(string name, Func<PlacementAttempt> fit)
    {
        var times = new double[100];
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < times.Length; ++i)
        {
            long t = Stopwatch.GetTimestamp();
            Require(fit().Placement != null);
            times[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        }
        long allocations = (GC.GetAllocatedBytesForCurrentThread() - start) / times.Length;
        Array.Sort(times);
        Console.WriteLine($"tensor {name} p50={times[49]:F3}ms p95={times[94]:F3}ms p99={times[98]:F3}ms allocated={allocations}B");
    }

    private static void CheckRoutedAttention()
    {
        var config = new DecoderConfig
        {
            ModelType = "llama", HiddenSize = 64, IntermediateSize = 96, NumHiddenLayers = 2,
            NumAttentionHeads = 4, NumKeyValueHeads = 2, MaxPositionEmbeddings = 64,
            VocabSize = 128, TieWordEmbeddings = true, TorchDtype = "bfloat16",
            Experts = new(6, 2, 96, 0, "ed", ExpertPacking.Separate, true, "silu")
        };
        var model = config.Shape;
        var work = new Workload(32, 4, WeightBytes: 2, ReturnToEmbedding: true, Frames: 1, SourceWeightBytes: 2);
        LayerRange[] parts =
        [
            new(0, 2) { Slice = new(0, 2, 0, 2, 0, 1, 0, 48) },
            new(0, 2) { Slice = new(1, 2, 2, 2, 1, 1, 48, 48) }
        ];
        var job = new ClusterJob(Guid.NewGuid(), new HubRevision("test/model", new string('b', 40), false, config),
            work, parts, 1, 0, 0, 0, 1 << 20);
        const int tokens = 5;
        long minimum = RelayTraffic.Minimum(job, new(1, 1, 1, 1, 1, 0, 1) { InputPositions = tokens }).FinalBytes;
        long forecast = RelayTraffic.Estimate(model, work, new(2, tokens), parts).FinalBytes;
        Require(forecast == minimum + 2L * tokens * model.Width &&
            TensorCalls.AttentionExtraBytes(model, work with { WeightBytes = 4 }) == 0);
    }

    private static void CheckReceipts()
    {
        var config = new DecoderConfig { ModelType = "llama", HiddenSize = 32, IntermediateSize = 63,
            NumHiddenLayers = 2, NumAttentionHeads = 4, NumKeyValueHeads = 1, MaxPositionEmbeddings = 64,
            VocabSize = 128, TieWordEmbeddings = true, TorchDtype = "bfloat16" };
        var revision = new HubRevision("test/model", new string('a', 40), false, config);
        foreach (int bytes in new[] { 4, 2 })
        foreach (bool direct in new[] { true, false })
        {
            var work = new Workload(32, 4, WeightBytes: bytes, ReturnToEmbedding: true, Frames: 3, SourceWeightBytes: 2);
            var parts = PipelinePlanner.WaitingStages(config.Shape with { Layers = 1 }, work, [], 2, 8)
                .Select(s => s.Layers with { Count = 2 }).ToArray();
            var job = new ClusterJob(Guid.NewGuid(), revision, work, parts, 3, 0, 0, 1, 1 << 20);
            job.ValidatePurpose();
            var replay = JsonSerializer.Deserialize<ClusterJob>(JsonSerializer.Serialize(job, LanguageStore.Json), LanguageStore.Json)!;
            Require(replay.Layers.SequenceEqual(parts));
            var session = Guid.NewGuid();
            var stage = new StageDefinition(config, work, parts[1]);
            var request = new DecoderRequest(DecoderOp.TensorAttention, session, Activations: new float[64]);
            Require(DecoderPayload.ValidateFollower(stage, DecoderCodec.ReadRequest(DecoderCodec.Encode(request))) == 2);
            Reject(() => DecoderPayload.ValidateFollower(stage, request with { Op = DecoderOp.Decode }));
            Reject(() => DecoderPayload.ValidateFollower(stage, request with { Op = DecoderOp.TensorOutput }));
            Reject(() => DecoderPayload.ValidateFollower(stage, request with { Position = 31 }));
            Reject(() => DecoderPayload.ValidateFollower(stage, request with { Tokens = [1, 2] }));
            const int positions = 7, chunks = 4, phases = 4, calls = chunks * phases + 1;
            int header = direct ? PeerLink.DirectHeader : PeerLink.SocketHeader;
            long send = (PeerLink.RequestBytes + header) * calls + positions * phases * config.HiddenSize * bytes;
            long receive = (PeerLink.ReplyBytes + header) * calls + positions * phases * config.HiddenSize * bytes;
            var usage = new GenerationUsage(5, [3], ["length"], [5], [null]);
            var lead = new WorkerResult(0, 0, 1, calls + chunks * (2 + (bytes == 2 ? phases : 0)),
                send, receive, positions, "abc", null, null, null, 0, direct ? 1 : 0, Usage: usage);
            var peer = new WorkerResult(1, 0, 1, calls, receive, send + header, positions, null, null, null,
                null, 0, direct ? 1 : 0);
            var traffic = new PeerLink.Traffic(direct, direct ? 0 : calls, direct ? 0 : send + header, direct ? 0 : receive);
            void Check(WorkerResult a, WorkerResult b) => ExecutionRoom.ValidateGroup(job, 3, 3, [a, b], [traffic]);
            Check(lead, peer);
            Require(RelayTraffic.Estimate(config.Shape, work, new(2, 5), parts).FinalBytes ==
                (PeerLink.RequestBytes + PeerLink.ReplyBytes + 2 * PeerLink.SocketHeader) * calls +
                PeerLink.SocketHeader + 2 * positions * phases * config.HiddenSize * bytes);
            Reject(() => Check(lead with { Calls = lead.Calls + 1 }, peer));
            Reject(() => Check(lead, peer with { Calls = peer.Calls - 1 }));
            Reject(() => Check(lead with { ReceivedBytes = 1 }, peer with { SentBytes = 1 }));
        }
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Expected an invalid tensor assignment to be refused.");
    }
}
