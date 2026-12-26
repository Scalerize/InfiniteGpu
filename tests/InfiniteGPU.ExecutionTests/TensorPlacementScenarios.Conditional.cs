using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.ExecutionTests;

internal static partial class TensorPlacementScenarios
{
    private static void CheckIndexedReceipts()
    {
        const int width = 64, positions = 7, chunks = 4;
        const int header = PeerLink.SocketHeader;
        foreach (bool latent in new[] { true, false })
        foreach (bool extended in new[] { true, false })
        foreach (int precision in new[] { 4, 2 })
        foreach (bool paged in new[] { true, false })
        {
            var index = new GroupedKeyIndex(2, 16, latent ? 1 : 2, 4);
            var config = new DecoderConfig
            {
                ModelType = latent ? "latent_attention" : "qwen3", HiddenSize = width, IntermediateSize = 192,
                NumHiddenLayers = 2, NumAttentionHeads = 2, NumKeyValueHeads = 2,
                HeadDim = 32, MaxPositionEmbeddings = 64, VocabSize = 128, TieWordEmbeddings = true,
                Latent = latent ? new(24, 16, 24, 8, 16, true, index, "is", false,
                    extended ? new(0, 2, 3, 4, "model.loop_damp_gates.") : null) : null,
                Delta = latent ? null : new DeltaGeometry("ir", 2, 4, 16, 4, 8)
                {
                    Index = index, RawParameters = extended,
                    Streams = extended ? new(3, 16, new([0, 1], 3, 2, 64, 3, 160, 2, 1)) : null
                }
            };
            var codes = WeightLayout.ForStage(config.Shape, new(0, 2), false)
                .Select(t => (byte)(t.StorageType == "I64" ? GgmlType.I64 : GgmlType.F32));
            config = config with { Storage = new(codes.ToArray(), false, false) };
            var model = config.Shape;
            var work = new Workload(32, 4, WeightBytes: precision, ReturnToEmbedding: true, Frames: 3,
                SourceWeightBytes: 4) { AttentionPageTokens = paged ? 2 : 0, StreamWeights = paged };
            var routing = new PlacementOptions(3, 5) { AllowTensorSlices = true };
            var result = PipelinePlanner.Fit(model, work, [Device(1, 1), Device(2, 1), Device(3, 1)],
                3, routing, false, default);
            var parts = result.Placement!.Stages.Select(s => s.Layers).ToArray();
            Require(parts is [{ Slice.Heads: 1 }, { Slice.Heads: 1 }, { Slice.Heads: 0 }]);
            Require(Math.Abs(parts.Sum(l => l.Slice!.Fraction(model)) - 1) < 1e-20m);
            var revision = new HubRevision("test/model", new string('a', 40), false, config);
            var job = new ClusterJob(Guid.NewGuid(), revision, work, parts, 3, 0, 0, 1, 1 << 20);
            job.ValidatePurpose();
            int choices = (latent ? 3 * 4 : 2 * 2) * sizeof(int);
            int visits = latent && extended ? 6 : 2;
            var reports = new WorkerResult[3];
            var links = new PeerLink.Traffic[2];
            long totalSent = 0, totalReceived = 0;
            for (int i = 1; i < 3; ++i)
            {
                int phases = visits * (i == 1 ? 2 : 1);
                int projected = parts[i].Slice!.TokenCount == 0 ? 0 : 3;
                int calls = chunks * phases + 1 + projected;
                long sent = (PeerLink.RequestBytes + header) * calls +
                    (positions * phases + projected) * width * precision + (i == 1 ? choices : 0);
                long received = (PeerLink.ReplyBytes + header) * calls + positions * phases * width * precision;
                totalSent += sent;
                totalReceived += received;
                reports[i] = new(i, 0, 1, calls, received, sent + header, positions, null, null, null, null, 0, 0);
                links[i - 1] = new(false, calls, sent + header, received);
            }
            int operations = 2 + visits * (precision == 2 || extended ? 4 : 2);
            reports[0] = new(0, 0, 1, chunks * operations + 1, totalSent, totalReceived,
                positions, "abc", null, null, null, 0, 0, Usage: new(5, [3], ["length"], [5], [null]));
            ExecutionRoom.ValidateGroup(job, 3, 3, reports, links);
            var relay = RelayTraffic.Estimate(model, work, routing, parts);
            long bytes = totalSent + totalReceived + 2 * header;
            Require(relay.Fits([false, false], bytes) && !relay.Fits([false, false], bytes - 1));
            reports[1] = reports[1] with { ReceivedBytes = reports[1].ReceivedBytes - choices };
            Reject(() => ExecutionRoom.ValidateGroup(job, 3, 3, reports, links));
        }
        Console.WriteLine("PASS indexed MLA and delta attention, shared decisions, paging, receipts and relay budgets.");
    }

    private static void CheckSelectiveReceipts()
    {
        foreach (bool fullResidual in new[] { true, false })
        foreach (int precision in new[] { 4, 2 })
        {
            const int width = 64;
            var state = new SelectiveStateGeometry("backbone.", 16, 8, 4, true, true, fullResidual);
            var config = new DecoderConfig
            {
                ModelType = "selective_state_space", HiddenSize = width, IntermediateSize = 192,
                NumHiddenLayers = 1, NumAttentionHeads = 0, NumKeyValueHeads = 0, HeadDim = 0,
                MaxPositionEmbeddings = 64, VocabSize = 64, TieWordEmbeddings = true, StateSpace = state
            };
            var codes = WeightLayout.ForStage(config.Shape, new(0, 1), false).Select(_ => (byte)GgmlType.F32);
            config = config with { Storage = new(codes.ToArray(), false, false) };
            var model = config.Shape;
            var revision = new HubRevision("test/model", new string('c', 40), false, config);
            var work = new Workload(32, 4, WeightBytes: precision, ReturnToEmbedding: true, Frames: 3, SourceWeightBytes: 4);
            var routing = new PlacementOptions(2, 5) { AllowTensorSlices = true };
            var offers = new[] { Device(1, 1), Device(2, 1) };
            var result = PipelinePlanner.Fit(model, work, offers, 2, routing, false, default);
            var layers = result.Placement!.Stages.Select(s => s.Layers).ToArray();
            Require(layers is [{ Slice.Heads: 0 }, { Slice.Heads: 0 }]);
            Require(Math.Abs(layers.Sum(l => l.Slice!.Fraction(model)) - 1) < 1e-20m);
            // Legacy mixer factors scale with the local channels. Give each
            // worker exactly its asymmetric disk share, including temporary space.
            var restored = work with { AdapterRank = 8, InferenceOnly = true, SpoolAdapter = true };
            LayerRange[] cuts = [new(0, 1) { Slice = new(0, 2, 0, 0, 0, 0, 0, 61) },
                new(0, 1) { Slice = new(1, 2, 0, 0, 0, 0, 61, 131) }];
            var tight = offers.Select((o, i) => o with
                { CacheLimitBytes = PipelinePlanner.DiskBytes(model, restored, cuts[i]) }).ToArray();
            var fit = PipelinePlanner.Plan(model, restored, tight, 2, routing);
            Require(fit.Stages.All(stage => PipelinePlanner.DiskBytes(model, restored, stage.Layers)
                <= tight.Single(w => w.Id == stage.Worker).CacheLimitBytes));
            var job = new ClusterJob(Guid.NewGuid(), revision, work, layers, 3, 0, 0, 1, 1 << 20);
            job.ValidatePurpose();
            const int positions = 7, chunks = 4;
            const int header = PeerLink.SocketHeader;
            int projected = layers[1].Slice!.TokenCount > 0 ? 3 : 0;
            int calls = 2 * chunks + 1 + projected;
            long values = positions * (width + state.Projected);
            long sent = (PeerLink.RequestBytes + header) * calls + (values + projected * width) * precision;
            long received = (PeerLink.ReplyBytes + header) * calls + values * precision;
            int reductions = precision == 2 && !fullResidual ? 3 : 2;
            var leader = new WorkerResult(0, 0, 1, chunks * (2 + reductions) + 1, sent, received,
                positions, "abc", null, null, null, 0, 0, Usage: new(5, [3], ["length"], [5], [null]));
            var peer = new WorkerResult(1, 0, 1, calls, received, sent + header, positions, null, null, null, null, 0, 0);
            var link = new PeerLink.Traffic(false, calls, sent + header, received);
            ExecutionRoom.ValidateGroup(job, 3, 3, [leader, peer], [link]);
            var relay = RelayTraffic.Estimate(model, work, routing, layers);
            Require(relay.FinalBytes == sent + received + header);
            Reject(() => ExecutionRoom.ValidateGroup(job, 3, 3, [leader, peer with { Calls = calls - 1 }], [link]));
            Require(PipelinePlanner.Fit(model, work, offers.Select(o => o with { MemoryBytes = 1 }).ToArray(),
                2, routing, false, default).Placement == null);
        }
        Console.WriteLine("PASS selective scan tensor groups, FP32 and BF16 residuals, asymmetric exchanges.");
    }

    private static void CheckConditionalReceipts()
    {
        foreach (bool relative in new[] { false, true })
        foreach (int precision in new[] { 4, 2 })
        foreach (bool direct in new[] { false, true })
        {
            const int width = 32, prefix = 4;
            var cross = new CrossAttentionGeometry("decoder.", "embed", "embed", 5, 5, prefix,
                false, relative, false, true, relative ? "" : new string((char)8191, 1), !relative)
            {
                VariableRows = relative, AutomaticPrefix = relative ? null : ".?..",
                Relative = relative ? new(8, 16, true, true, false, 4) : null
            };
            var config = new DecoderConfig
            {
                ModelType = "cross_attention", HiddenSize = width, IntermediateSize = 128,
                NumHiddenLayers = 1, NumAttentionHeads = 2, NumKeyValueHeads = 2, MaxPositionEmbeddings = 64,
                VocabSize = 128, TieWordEmbeddings = true, AttentionBias = !relative, MlpBias = !relative,
                CrossAttention = cross
            };
            var codes = WeightLayout.ForStage(config.Shape, new(0, 1), false).Select(_ => (byte)GgmlType.F32);
            config = config with { Storage = new(codes.ToArray(), false, false) };
            var revision = new HubRevision("test/model", new string('b', 40), false, config);
            int rows = relative ? 3 : 5;
            var work = new Workload(32, 2, WeightBytes: precision, ReturnToEmbedding: true, Frames: 3, SourceWeightBytes: 4)
                { LeaderMediaFileBytes = 9 + 24 + rows * width * 4 };
            var routing = new PlacementOptions(3, prefix) { AllowTensorSlices = true };
            var result = PipelinePlanner.Fit(config.Shape, work, [Device(1, 1), Device(2, 1), Device(3, 1)],
                3, routing, false, default);
            var layers = result.Placement!.Stages.Select(s => s.Layers).ToArray();
            Require(layers is [{ Slice.Heads: 1 }, { Slice.Heads: 1 }, { Slice.Heads: 0 }]);
            var job = new ClusterJob(Guid.NewGuid(), revision, work, layers, 3, 0, 0, 1, 1 << 20)
            {
                SourceWindows = 1, WindowsByItem = relative ? [1] : null, SourceRowsByWindow = relative ? [rows] : null
            };
            job.ValidatePurpose();
            int header = direct ? PeerLink.DirectHeader : PeerLink.SocketHeader;
            const int positions = prefix + 2;
            int chunks = relative ? 4 : 5; // Speech detects the language before processing the remainder.
            int uploads = (rows + 1) / 2;
            int passes = precision == 2 || !relative ? 6 : 3;
            var usage = new GenerationUsage(prefix, [3], ["length"], [prefix], [null]);
            var reports = new WorkerResult[3];
            var links = new PeerLink.Traffic[2];
            long totalSent = 0, totalReceived = 0;
            for (int i = 1; i < 3; i++)
            {
                int phases = i == 1 ? 3 : 1;
                int calls = chunks * phases + 1 + (i == 1 ? uploads : 0);
                long sent = (PeerLink.RequestBytes + header) * calls +
                    (positions * phases + (i == 1 ? rows : 0)) * width * precision;
                long received = (PeerLink.ReplyBytes + header) * calls + positions * phases * width * precision;
                totalSent += sent;
                totalReceived += received;
                reports[i] = new(i, 0, 1, calls, received, sent + header, positions, null, null, null, null, 0, direct ? 1 : 0);
                links[i - 1] = new(direct, direct ? 0 : calls, direct ? 0 : sent + header, direct ? 0 : received);
            }
            reports[0] = new(0, 0, 1, chunks * (2 + passes) + uploads + 1, totalSent, totalReceived,
                positions, "abc", null, null, null, 0, direct ? 2 : 0, Usage: usage);
            ExecutionRoom.ValidateGroup(job, 3, 3, reports, links);
            if (!relative && !direct)
            {
                var relay = RelayTraffic.Estimate(config.Shape, work, routing, layers);
                long bytes = totalSent + totalReceived + 2 * header;
                Require(relay.Fits([false, false], bytes) && !relay.Fits([false, false], bytes - 1));
            }
            reports[2] = reports[2] with { Calls = reports[2].Calls + uploads };
            Reject(() => ExecutionRoom.ValidateGroup(job, 3, 3, reports, links));
        }
        Console.WriteLine("PASS conditional tensor ranks, source lengths, automatic prefix and FFN-only traffic.");
    }
}
