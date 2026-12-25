using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private static void ReceiptChecks(Group group)
    {
        int cases = 0;
        foreach (bool direct in new[] { false, true })
        foreach (bool tied in new[] { false, true })
        foreach (int precision in new[] { 2, 4 })
        {
            foreach (int sequences in new[] { 1, 3, 7 })
            foreach (int chunk in new[] { 1, 2, 16 })
            {
                var job = group.Job with
                {
                    JsonLines = sequences > 1, SequenceCount = sequences, MaxNewTokens = 3,
                    Workload = group.Job.Workload with { ChunkTokens = chunk, ReturnToEmbedding = tied, WeightBytes = precision }
                };
                int positions = 0, calls = 0, emitted = 0;
                foreach (var prompt in new[] { 1, 4, 12, 20, 30, 35, 60 }.Take(sequences))
                {
                    int generated = 1 + prompt % 3;
                    positions += prompt + generated - 1;
                    calls += (prompt + chunk - 1) / chunk + generated;
                    emitted += generated;
                }
                int work = sequences * job.MaxNewTokens;
                Verify(job, direct, work, sequences == 1 ? 1 : work, calls, positions,
                    tied ? emitted : 0, positions, tied ? emitted : 0, 0);
                var projected = job with
                {
                    Model = job.Model with { Config = job.Model.Config with { Axes = new(2, 1, 1, true) } },
                    Workload = job.Workload with { LeaderMediaFileBytes = 1 }
                };
                Verify(projected, direct, work, sequences == 1 ? 1 : work, calls, positions,
                    tied ? emitted : 0, positions, tied ? emitted : 0, 3 * sizeof(int) * positions);
                cases += 2;
            }

            // Row 0 ends at the original boundary, row 1 crosses during generation,
            // row 2 starts extended. Only the second row has to rebuild its prefix.
            var divisors = Enumerable.Repeat(1d, group.Job.Model.Config.Shape.HeadWidth / 2).ToArray();
            var extended = group.Job.Model.Config with
            {
                OriginalMaxPositionEmbeddings = 6,
                RopeScaling = JsonSerializer.SerializeToElement(new
                    { type = "longrope", short_factor = divisors, long_factor = divisors })
            };
            var usage = new GenerationUsage(19, [3, 3, 3], ["length", "length", "length"], [4, 6, 9], [null, null, null]);
            foreach (int chunk in new[] { 1, 2, 4, 16 })
            {
                var job = group.Job with
                {
                    Model = group.Job.Model with { Config = extended },
                    JsonLines = true, SequenceCount = 3, MaxNewTokens = 3,
                    Workload = group.Job.Workload with { ChunkTokens = chunk, ReturnToEmbedding = tied, WeightBytes = precision }
                };
                int calls = new[] { 4, 6, 9, 7 }.Sum(length => (length + chunk - 1) / chunk) + 9;
                Verify(job, direct, 9, 9, calls, 31, tied ? 9 : 0, 31, tied ? 9 : 0, 0, usage);
                cases++;
            }

            // Two recordings, three independent windows. The leader must send
            // every source row once, without an activation in the reply.
            const int sourceRows = 5, prefix = 4;
            const string tokens = "decoder.embed_tokens.weight";
            var cross = new CrossAttentionGeometry("decoder.", tokens, tied ? tokens : "proj.weight",
                sourceRows, 5, prefix, false, true, false, true,
                new string((char)8191, group.Job.Model.Config.NumHiddenLayers), false);
            var conditional = group.Job.Model.Config with
            {
                ModelType = "cross_attention", CrossAttention = cross, AttentionBias = true, MlpBias = true,
                NumKeyValueHeads = group.Job.Model.Config.NumAttentionHeads, TieWordEmbeddings = tied
            };
            var lengths = new GenerationUsage(12, [3, 3, 3], ["length", "length", "length"],
                [prefix, prefix, prefix], [null, null, null]);
            foreach (int chunk in new[] { 1, 2, 4, 16 })
            {
                var job = group.Job with
                {
                    Model = group.Job.Model with { Config = conditional },
                    JsonLines = true, SequenceCount = 2, SourceWindows = 3, MaxNewTokens = 3,
                    Workload = group.Job.Workload with { ChunkTokens = chunk, ReturnToEmbedding = tied,
                        WeightBytes = precision, LeaderMediaFileBytes = 9 * 2 + 3 * (24 + sourceRows * 64 * 4) }
                };
                int upload = (sourceRows + chunk - 1) / chunk;
                int calls = 3 * (upload + (prefix + chunk - 1) / chunk + 3);
                Require(job.SourcePositions() == 15 && job.SourceCalls() == 3 * upload);
                Verify(job, direct, 9, 9, calls, 18, tied ? 9 : 0, 33, tied ? 9 : 0, 0, lengths);
                cases++;

                // Item 0 uses two memory banks, item 1 uses one. Source rows exclude
                // decoder prefixes. The extra source EOS is never billed.
                var variable = conditional with
                {
                    CrossAttention = cross with { VariableRows = true },
                    EosTokenId = JsonSerializer.SerializeToElement(2)
                };
                var translation = job with
                {
                    Model = job.Model with { Config = variable },
                    WindowsByItem = [2, 1], SourceRowsByWindow = [5, 3, 2],
                    Workload = job.Workload with { LeaderMediaFileBytes = 9 * 2 + 3 * 24 + 10 * 64 * 4 }
                };
                translation.ValidatePurpose();
                int chunks = upload + (3 + chunk - 1) / chunk + (2 + chunk - 1) / chunk;
                int transfer = chunks + 3 * ((prefix + chunk - 1) / chunk);
                Require(translation.SourcePositions() == 10 && translation.SourceCalls() == chunks);
                Require(translation.MaximumOutputSteps() == 7);
                var plainText = lengths with { GeneratedTokens = [1, 2, 3] };
                Verify(translation, direct, 7, 7, transfer + 6, 15, tied ? 6 : 0, 25, tied ? 6 : 0, 0, plainText);
                // Immediate EOS frees the first window's allowance for the second.
                var early = lengths with
                {
                    GeneratedTokens = [1, 3, 3], FinishReasons = ["stop", "length", "length"],
                    EndTokenIds = [2, null, null]
                };
                Verify(translation, direct, 7, 7, transfer + 7, 16, tied ? 7 : 0, 26, tied ? 7 : 0, 0, early);
                cases += 2;

                var detection = conditional with { CrossAttention = cross with { AutomaticPrefix = ".?.." } };
                foreach (int selected in new[] { 0, 1, 2, 3 })
                {
                    var automatic = job with { Model = job.Model with { Config = detection }, ExplicitLanguageWindows = selected };
                    int plain = (prefix + chunk - 1) / chunk;
                    int extra = 1 + (prefix - 1 + chunk - 1) / chunk - plain;
                    int detected = 3 - selected;
                    int projections = tied ? 9 + detected : 0;
                    Verify(automatic, direct, 9, 9, calls + extra * detected, 18, projections, 33, projections, 0, lengths);
                    cases++;
                }
            }

            var training = group.Job with
            {
                Epochs = 2, MaxNewTokens = 0, SequencesPerStep = 3, JsonLines = true,
                Workload = group.Job.Workload with { AdapterRank = 8, ReturnToEmbedding = tied, WeightBytes = precision }
            };
            const int steps = 4, frames = 7, targets = 70;
            // Each packed forward is paired with an upstream gradient. For an untied final
            // projection the Loss request carries targets in place of that downstream gradient.
            int rows = tied ? targets * 2 : targets;
            Verify(training, direct, steps, steps, 2 * frames + 2 * steps, targets, tied ? frames : 0,
                rows, rows, 4 * sizeof(int) + (tied ? 0 : targets * sizeof(int)));
            cases++;
        }
        GroupDownloads(group);
        FragmentedTransfer(group.Job);
        Console.WriteLine($"PASS {cases} receipt layouts for early EOS, JSONL, BF16, rotary grids, encoder windows, training, plus large direct packets.");

        void Verify(ClusterJob job, bool direct, int work, int progress, int calls, int positions,
            int projections, int inputs, int outputs, int extra, GenerationUsage? usage = null)
        {
            int header = direct ? PeerLink.DirectHeader : PeerLink.SocketHeader;
            int width = job.Workload.WeightBytes * job.Model.Config.HiddenSize;
            // Every frame in these small fixtures fits one direct packet.
            long sent = (PeerLink.RequestBytes + header) * calls + inputs * width + extra;
            long received = (PeerLink.ReplyBytes + header) * calls + outputs * width;
            var traffic = new PeerLink.Traffic(direct, direct ? 0 : calls, direct ? 0 : sent + header, direct ? 0 : received);
            int version = job.Epochs > 0 ? work : 0;
            var leader = new WorkerResult(0, version, 1, calls + projections, sent, received, positions,
                null, null, null, null, 0, direct ? 1 : 0);
            var peer = leader with { Index = 1, SentBytes = received, ReceivedBytes = sent + header, Calls = calls };
            if (usage != null)
            {
                leader = leader with { Usage = usage, Text = JsonSerializer.Serialize(Enumerable.Repeat("text", job.SequenceCount)) };
                var lease = group.Leases[0];
                var assignment = new WorkerAssignment(job, 0, lease.SubtaskId, null, 60, 60, 30);
                var member = new ReservedMember("owner", lease, assignment, 4L << 30, DateTime.UnixEpoch, null);
                var ready = new WorkerReady(128, 128, 1, 8L << 20, work, 0, 0);
                RunReports.Check(member, ready, leader, work, 1);
                var paid = RunReports.Create(member, ready, leader, DateTime.UnixEpoch).Metrics;
                if (job.WindowsByItem != null)
                {
                    Require(paid.InputUnits == 9 && paid.OutputUnits == 6);
                    var tampered = usage with
                    {
                        GeneratedTokens = [2, usage.GeneratedTokens[1] - 1, 3],
                        FinishReasons = ["length", "length", "length"], EndTokenIds = [null, null, null]
                    };
                    bool rejected = false;
                    try { RunReports.Check(member, ready, leader with { Usage = tampered }, work, 1); }
                    catch (InvalidDataException) { rejected = true; }
                    Require(rejected);
                }
                else Require(paid.InputUnits == (job.SourceWindows > 0 ? 12 : 19) && paid.OutputUnits == 9);
                Reject(leader with { Usage = usage with { PromptTokensBySequence = [4, 7, 8] } }, peer);
                Reject(leader with { TokenCount = 25 }, peer with { TokenCount = 25 });
                if (job.SourceWindows > 0)
                {
                    Reject(leader with { Usage = usage with { PromptTokensBySequence = [3, 4, 5] } }, peer);
                    Reject(leader with { Usage = usage with { PromptTokensBySequence = null } }, peer);
                    Reject(leader with { Calls = leader.Calls - 1 }, peer with { Calls = calls - 1 });
                }
            }
            ExecutionRoom.ValidateGroup(job, work, progress, [leader, peer], [traffic]);

            Reject(leader with { SentBytes = sent + 1 }, peer);
            if (job.Workload.LeaderMediaFileBytes > 0 && direct)
            {
                long shortPacket = sent - extra - job.SourcePositions() * width;
                Reject(leader with { SentBytes = shortPacket }, peer with { ReceivedBytes = shortPacket + header });
            }
            Reject(leader, peer with { Version = version + 1 });
            Reject(leader, peer with { TokenCount = positions + 1 });
            Reject(leader, peer with { Calls = calls + 1 });
            Reject(leader, peer with { DirectLinks = direct ? 0 : 1 });
            Reject(leader with { TokenCount = positions * 10 }, peer with { TokenCount = positions * 10 });
            if (job.JsonLines) Reject(leader, peer, progress - 1);

            void Reject(WorkerResult a, WorkerResult b, int? completed = null)
            {
                try { ExecutionRoom.ValidateGroup(job, work, completed ?? progress, [a, b], [traffic]); }
                catch (InvalidDataException) { return; }
                throw new InvalidOperationException("Accepted inconsistent worker counts.");
            }
        }
    }

    private static void GroupDownloads(Group group)
    {
        var job = group.Job with { Workload = group.Job.Workload with { StreamWeights = true, PhaseWeights = true } };
        var shape = job.Model.Config.Shape;
        var range = job.Layers[1];
        long bytes = PipelinePlanner.StoredBytes(shape, job.Workload, range);
        long minimum = PipelinePlanner.DiskBytes(shape, job.Workload, range);
        var lease = group.Leases[1];
        var assignment = new WorkerAssignment(job, 1, lease.SubtaskId, null, 60, 60, 30) { StorageLimitBytes = minimum };
        var now = DateTime.UnixEpoch;
        var member = new ReservedMember("owner", lease, assignment, 4L << 30, now, null);
        int tensors = WeightLayout.ForStage(shape, range, job.Workload.ReturnToEmbedding).Count();
        var ready = new WorkerReady(bytes, 64, tensors, 8L << 20, 1, 0, 0);
        var result = new WorkerResult(1, 0, 300, 2, 0, 0, 2, null, null, null, null, 0, 0)
            { CumulativeWeightBytes = 2 * bytes + 17 };
        RunReports.CheckReady(member, ready);
        RunReports.Check(member, ready, result, 1, 1);
        var report = RunReports.Create(member, ready, result, now);
        var repeated = RunReports.Create(member, ready, result with { CumulativeWeightBytes = 3 * bytes }, now);
        Require(JsonSerializer.Serialize(report.Metrics) == JsonSerializer.Serialize(repeated.Metrics));
        var payload = JsonSerializer.SerializeToElement(report.Outputs)[0].GetProperty("payload").GetString()!;
        using var data = JsonDocument.Parse(payload);
        Require(data.RootElement.GetProperty("assignedBytes").GetInt64() == bytes &&
            data.RootElement.GetProperty("downloadedBytes").GetInt64() == 2 * bytes + 17);
        Reject(() => RunReports.CheckReady(member with { Assignment = assignment with { StorageLimitBytes = null } }, ready));
        Reject(() => RunReports.CheckReady(member with { Assignment = assignment with { StorageLimitBytes = minimum - 1 } }, ready));
        Reject(() => RunReports.CheckReady(member, ready with { DownloadedBytes = bytes + 1 }));
        Reject(() => RunReports.Check(member, ready, result with { CumulativeWeightBytes = 63 }, 1, 1));
        Reject(() => RunReports.Check(member, ready, result with { CumulativeWeightBytes = null }, 1, 1));
        Reject(() => RunReports.Check(member with { Assignment = assignment with { Job = group.Job, StorageLimitBytes = null } },
            ready, result, 1, 1));
        Console.WriteLine("PASS phased storage, cumulative group reads and identical settlement metrics.");

        static void Reject(Action submit)
        {
            try { submit(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Accepted inconsistent group receipts.");
        }
    }

    private static void FragmentedTransfer(ClusterJob sample)
    {
        var job = sample with
        {
            Model = sample.Model with { Config = sample.Model.Config with { HiddenSize = 5120, TieWordEmbeddings = false } },
            Workload = sample.Workload with { ChunkTokens = 128, ContextTokens = 512, WeightBytes = 2, ReturnToEmbedding = false },
            MaxNewTokens = 3, FrameLimit = 4 << 20
        };
        // 300 prefill positions, two decode steps and one release. One FP32 fallback packet may
        // share a stream with losslessly packed BF16 activations. No model or tensor allocation.
        int[] rows = [128, 128, 44, 1, 1, 0];
        long sent = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            long body = PeerLink.RequestBytes + rows[i] * job.Model.Config.HiddenSize * (i == 1 ? 4 : 2);
            long packets = (long)Math.Ceiling((double)body / (PeerLink.DirectPacket - PeerLink.DirectHeader));
            sent += body + packets * PeerLink.DirectHeader;
        }
        var received = rows.Length * (PeerLink.ReplyBytes + PeerLink.DirectHeader);
        var leader = new WorkerResult(0, 0, 1, rows.Length, sent, received, 302, null, null, null, null, 0, 1);
        var peer = leader with { Index = 1, SentBytes = received, ReceivedBytes = sent + PeerLink.DirectHeader };
        PeerLink.Traffic[] path = [new(true, 0, 0, 0)];
        ExecutionRoom.ValidateGroup(job, 3, 3, [leader, peer], path);
        try
        {
            // Matching reciprocal totals alone are insufficient when both reports imply fewer
            // bytes than a single activation vector.
            ExecutionRoom.ValidateGroup(job, 3, 3,
                [leader with { SentBytes = 500 }, peer with { ReceivedBytes = 500 + PeerLink.DirectHeader }], path);
        }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted impossible activation volume.");
    }
}
