using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.ExecutionTests;

internal static class StreamTransferScenarios
{
    private const int Rows = 11;

    internal static void Verify()
    {
        VerifyLoop();
        var lexical = new PerLayerEmbedding([0, 1, 2], 3, 2, 16, 4, 512, 2, 1);
        var config = new DecoderConfig
        {
            ModelType = "qwen3", NumHiddenLayers = 4, HiddenSize = 32, IntermediateSize = 64,
            NumAttentionHeads = 4, MaxPositionEmbeddings = 8192, VocabSize = 128,
            Axes = new(2, 1, 1, true),
            Delta = new("rrra", 1, 2, 8, 4, 8) { RawParameters = true, Streams = new(4, 2, lexical) }
        };
        var model = new HubRevision("test/weights", new string('a', 40), false, config);
        var policy = new LanguageOptions { FrameMiB = 1, ChunkTokens = 8192 };
        var work = DecoderWorkload.Create(model, policy, 8192, 1, 4, 1, mediaBytes: 128);
        int row = (128 + 3 * 4 + 3) * sizeof(int);
        Require(work.ChunkTokens == (policy.FrameBytes - DecoderPayload.FrameOverhead) / row);
        var job = new ClusterJob(Guid.NewGuid(), model, work, [new(0, 1), new(1, 2), new(3, 1)],
            1, 0, 0, 1, policy.FrameBytes);
        job.ValidatePurpose();
        Reject(() => (job with { Workload = work with { ChunkTokens = work.ChunkTokens + 1 } }).ValidatePurpose());
        var input = new DecoderRequest(DecoderOp.Decode, job.TaskId, Activations: new float[Rows * config.StateWidth])
            { LookupRows = new int[Rows * lexical.Heads * 2], RotaryPositions = new int[3 * Rows] };
        var stage = new StageDefinition(config, work, job.Layers[1]);
        var last = stage with { Layers = job.Layers[^1] };
        Require(DecoderPayload.ValidateFollower(stage, input) == Rows);
        Require(DecoderPayload.ValidateFollower(last, input with { LookupRows = null }) == Rows);
        Reject(() => DecoderPayload.ValidateFollower(last, input));
        Reject(() => DecoderPayload.ValidateFollower(stage, input with { LookupRows = null }));
        Reject(() => DecoderPayload.ValidateFollower(stage, input with { RotaryPositions = new int[3] }));
        Reject(() => DecoderPayload.ValidateFollower(stage, input with { Tokens = new int[Rows] }));
        var malformed = input.LookupRows!.ToArray();
        malformed[0] = lexical.Rows;
        Reject(() => DecoderPayload.ValidateFollower(stage, input with { LookupRows = malformed }));
        var gradient = new DecoderRequest(DecoderOp.Backward, job.TaskId, Activations: new float[Rows * config.HiddenSize]);
        Require(DecoderPayload.ValidateFollower(last, gradient) == 0);
        Reject(() => DecoderPayload.ValidateFollower(stage, gradient));
        foreach (bool tied in new[] { false, true })
        foreach (int bytes in new[] { 2, 4 })
        foreach (bool training in new[] { false, true })
            Compare(job with
            {
                Model = model with { Config = config with { TieWordEmbeddings = tied } },
                Workload = work with { WeightBytes = bytes, ReturnToEmbedding = tied,
                    LeaderMediaFileBytes = training ? 0 : 128, AdapterRank = training ? 4 : 0 },
                Epochs = training ? 1 : 0, MaxNewTokens = training ? 0 : 1
            }, input);
        Console.WriteLine("PASS stream-width relay traffic, per-layer addresses, media positions, frame limits and gradients.");
    }

    private static void VerifyLoop()
    {
        var root = Directory.CreateTempSubdirectory("loop-transfer-");
        try
        {
            InfiniteGPU.HubTests.LatentFixture.Write(root.FullName);
            var config = DecoderConfig.Read(root.FullName, archive: new SafeTensorArchive(root.FullName));
            var model = new HubRevision("test/weights", new string('a', 40), false, config);
            foreach (var layers in new LayerRange[][]
            {
                [new(0, 2), new(2, 3)],
                [new(0, 1), new(1, 1), new(2, 1), new(3, 1), new(4, 1)]
            })
            foreach (int bytes in new[] { 2, 4 })
            {
                var work = new Workload(Rows, Rows, WeightBytes: bytes, InferenceOnly: true);
                var job = new ClusterJob(Guid.NewGuid(), model, work, layers, 1, 0, 0, 1, 1 << 20);
                job.ValidatePurpose();
                var links = new PeerLink.Traffic[layers.Length - 1];
                var reports = new WorkerResult[layers.Length];
                var states = new float[Rows * config.HiddenSize];
                int[] selection = Enumerable.Range(0, Rows - 3).SelectMany(_ => new[] { 0, 1, 2 }).ToArray();
                long sent = 0, received = 0;
                for (int i = 1; i < layers.Length; i++)
                {
                    long up = PeerLink.SocketHeader, down = 0;
                    int passes = layers.Length == 2 ? 3 : i switch { 1 or 3 => 3, 2 => 2, _ => 1 };
                    for (int pass = 0; pass < passes; pass++)
                    {
                        var request = new DecoderRequest(pass == 0 ? DecoderOp.Decode : DecoderOp.Revisit,
                            job.TaskId, Activations: states)
                            { LookupRows = pass == 0 && layers[i].Start is 2 or 4 ? selection : null };
                        Require(DecoderPayload.ValidateFollower(new(config, work, layers[i]), request) == (pass == 0 ? Rows : 0));
                        var reply = new DecoderReply(Activations: i == layers.Length - 1 && pass == passes - 1 ? null : states)
                            { LookupRows = layers[i].End == 2 && pass == 0 || layers[i].End == 4 && pass == passes - 1 ? selection : null };
                        Exchange(request, reply);
                    }
                    Exchange(new(DecoderOp.Release, job.TaskId), new());
                    links[i - 1] = new(false, passes + 1, up, down);
                    reports[i] = new(i, 0, 1, passes + 1, down, up, Rows, null, null, null, null, 0, 0);
                    sent += up - PeerLink.SocketHeader;
                    received += down;

                    void Exchange(DecoderRequest request, DecoderReply reply)
                    {
                        up += PeerLink.SocketHeader + DecoderCodec.Encode(request, bytes == 2).Length;
                        down += PeerLink.SocketHeader + DecoderCodec.Encode(reply, compact: bytes == 2).Length;
                    }
                }
                reports[0] = new(0, 0, 1, layers.Length == 2 ? 4 : 2, sent, received, Rows, null, null, null, null, 0, 0)
                    { Usage = new(Rows, [1], ["length"], [Rows], [null]) };
                ExecutionRoom.ValidateGroup(job, 1, 1, reports, links);
                long total = links.Sum(link => link.ToLeader + link.ToWorker);
                var minimum = RelayTraffic.Minimum(job, new WorkerReady(32, 0, 1, 64, 1, 0, 1) { InputPositions = Rows });
                bool[] direct = new bool[links.Length];
                Require(minimum.Fits(direct, total) && !minimum.Fits(direct, total - 1));
                reports[1] = reports[1] with { Calls = reports[1].Calls - 1 };
                Reject(() => ExecutionRoom.ValidateGroup(job, 1, 1, reports, links));
            }
            Console.WriteLine("PASS loop relay, shared indices, BF16 and FP32 calls without double-counting tokens.");
        }
        finally { root.Delete(true); }
    }

    private static void Compare(ClusterJob job, DecoderRequest input)
    {
        bool training = job.Epochs > 0, tied = job.Workload.ReturnToEmbedding;
        if (training) input = input with { Op = DecoderOp.Forward, RotaryPositions = null };
        bool compact = job.Workload.WeightBytes == 2;
        var states = new DecoderReply(Activations: input.Activations);
        var head = tied ? new float[job.Model.Config.HiddenSize * (training ? Rows : 1)] : null;
        var finish = new DecoderRequest(DecoderOp.Release, job.TaskId);
        int calls = training ? 4 : 2;
        var links = new PeerLink.Traffic[2];
        var reports = new WorkerResult[3];
        long sent = 0, received = 0;
        for (int i = 1; i < 3; ++i)
        {
            long up = PeerLink.SocketHeader, down = 0;
            Exchange(i == 1 ? input : input with { LookupRows = null }, i == 1 ? states : new(Activations: head));
            if (training)
            {
                Exchange(i == 2 && !tied ? new(DecoderOp.Loss, job.TaskId, Tokens: new int[Rows]) :
                    new(DecoderOp.Backward, job.TaskId, Activations: i == 1 ? input.Activations : head), states);
                Exchange(new(DecoderOp.Prepare, job.TaskId), new());
                Exchange(new(DecoderOp.Commit, job.TaskId), new());
            }
            else Exchange(finish, new());
            links[i - 1] = new(false, calls, up, down);
            reports[i] = new(i, job.Epochs, 1, calls, down, up, Rows, null, null, null, null, 0, 0);
            sent += up - PeerLink.SocketHeader;
            received += down;

            void Exchange(DecoderRequest request, DecoderReply reply)
            {
                up += PeerLink.SocketHeader + DecoderCodec.Encode(request, compact).Length;
                down += PeerLink.SocketHeader + DecoderCodec.Encode(reply, compact: compact).Length;
            }
        }
        reports[0] = new(0, job.Epochs, 1, calls + (tied ? 1 : 0), sent, received, Rows, null, null, null, null, 0, 0);
        ExecutionRoom.ValidateGroup(job, 1, 1, reports, links);
        // All frames in this case fit one direct packet. Only the transport header changes.
        int extra = PeerLink.DirectHeader - PeerLink.SocketHeader;
        var directReports = reports.Select(r => r with
        {
            SentBytes = r.SentBytes + extra * calls * (r.Index == 0 ? 2 : 1),
            ReceivedBytes = r.ReceivedBytes + extra * (r.Index == 0 ? 2 * calls : calls + 1),
            DirectLinks = r.Index == 0 ? 2 : 1
        }).ToArray();
        ExecutionRoom.ValidateGroup(job, 1, 1, directReports, [new(true, 0, 0, 0), new(true, 0, 0, 0)]);
        var minimum = RelayTraffic.Minimum(job, new WorkerReady(32, 0, 1, 64, 1, 0, 1) { InputPositions = Rows });
        var estimate = RelayTraffic.Estimate(job.Model.Config.Shape, job.Workload, new(EstimatedInputTokens: Rows), job.Layers);
        foreach (var traffic in new[] { minimum, estimate })
        foreach (bool first in new[] { false, true })
        foreach (bool second in new[] { false, true })
        {
            long total = (first ? 0 : links[0].ToWorker + links[0].ToLeader) +
                         (second ? 0 : links[1].ToWorker + links[1].ToLeader);
            Require(traffic.Fits([first, second], total));
            if (total > 0) Require(!traffic.Fits([first, second], total - 1));
        }
        // Even self-consistent reports must not omit the owning stage's lookup payload.
        int missing = input.LookupRows!.Length * sizeof(int);
        links[0] = links[0] with { ToWorker = links[0].ToWorker - missing };
        reports[0] = reports[0] with { SentBytes = sent - missing };
        reports[1] = reports[1] with { ReceivedBytes = links[0].ToWorker };
        Reject(() => ExecutionRoom.ValidateGroup(job, 1, 1, reports, links));
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted inconsistent residual stream transfer.");
    }
}
