using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Compute.Cluster;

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
                cases++;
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
        FragmentedTransfer(group.Job);
        Console.WriteLine($"PASS {cases} receipt layouts for early EOS, JSONL, BF16, training, plus large direct packets.");

        static void Verify(ClusterJob job, bool direct, int work, int progress, int calls, int positions,
            int projections, int inputs, int outputs, int extra)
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
            ExecutionRoom.ValidateGroup(job, work, progress, [leader, peer], [traffic]);

            Reject(leader with { SentBytes = sent + 1 }, peer);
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
