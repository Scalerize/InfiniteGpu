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

namespace InfiniteGPU.ExecutionTests;

internal static class RelayPlacementScenarios
{
    internal static void Verify()
    {
        foreach (bool tied in new[] { false, true })
        foreach (int bytes in new[] { 2, 4 }) CompareFrames(bytes, tied);
        StreamTransferScenarios.Verify();
        CheckRoutes();
        Console.WriteLine("PASS mandatory prefill and LoRA relay bytes, direct paths, fallback and wire compatibility.");
    }

    private static void CompareFrames(int bytes, bool tied)
    {
        var config = new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = 3, HiddenSize = 32, IntermediateSize = 64,
            NumAttentionHeads = 4, MaxPositionEmbeddings = 512, VocabSize = 128, TieWordEmbeddings = tied
        };
        var model = new HubRevision("test/weights", new string('a', 40), false, config);
        var work = new Workload(512, 16, WeightBytes: bytes, ReturnToEmbedding: tied, Frames: 128);
        var job = new ClusterJob(Guid.NewGuid(), model, work, [new(0, 1), new(1, 1), new(2, 1)],
            128, 0, 0, 10, 4 << 20);
        var legacy = new WorkerReady(32, 0, 1, 64, 1, 0, 128);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(legacy, JsonSerializerOptions.Web);
        Require(body.AsSpan().IndexOf("inputPositions"u8) < 0);
        Require(new Message(MessageKind.Ready, body).Read<WorkerReady>(MessageKind.Ready).InputPositions == 0);
        Require(RelayTraffic.Minimum(job, legacy).Fits([false, false], 0));

        const int rows = 11;
        var ready = legacy with { InputPositions = rows };
        var activation = new float[rows * config.HiddenSize];
        var output = new DecoderReply(Activations: activation);
        var input = new DecoderRequest(DecoderOp.Decode, job.TaskId, Activations: activation);
        var release = new DecoderRequest(DecoderOp.Release, job.TaskId);
        long end = Exchange(release, new()) + PeerLink.SocketHeader;
        long intermediate = Exchange(input, output) + end;
        long final = Exchange(input, new(Activations: tied ? new float[config.HiddenSize] : null, TokenId: 7)) + end;
        var floor = RelayTraffic.Minimum(job, ready);
        Require(floor == new RelayTraffic(intermediate, final));
        Require(floor.Fits([true, true], 0));
        Require(floor.Fits([false, true], intermediate));
        Require(floor.Fits([true, false], final));
        Require(!floor.Fits([true, false], final - 1));
        Require(floor.Fits([false, false], intermediate + final));
        Require(!floor.Fits([false, false], intermediate + final - 1));
        // A 128-token cap does not require the relay to reserve all those tokens before EOS.
        var forecast = RelayTraffic.Estimate(config.Shape, work, new(EstimatedInputTokens: rows));
        Require(!forecast.Fits([true, false], final));
        Require(forecast.MaximumStages(forecast.FinalBytes, 3) == 2);
        Require(forecast.MaximumStages(forecast.FinalBytes - 1, 3) == 1);
        Require(forecast.MaximumStages(forecast.FinalBytes + forecast.IntermediateBytes, 3) == 3);

        job = job with { Workload = work with { AdapterRank = 4 }, MaxNewTokens = 0, Epochs = 1 };
        var forward = input with { Op = DecoderOp.Forward };
        var backward = input with { Op = DecoderOp.Backward };
        var loss = new DecoderRequest(DecoderOp.Loss, job.TaskId, Tokens: new int[rows]);
        long update = Exchange(new(DecoderOp.Prepare, job.TaskId), new()) +
                      Exchange(new(DecoderOp.Commit, job.TaskId), new()) + PeerLink.SocketHeader;
        long both = Exchange(forward, output) + Exchange(backward, output) + update;
        var training = RelayTraffic.Minimum(job, ready with { TotalSteps = 1 });
        Require(training == new RelayTraffic(both, tied ? both : Exchange(forward, new()) + Exchange(loss, output) + update));
        var exclusive = job with { Workload = job.Workload with { TrainingOnly = true } };
        exclusive.ValidatePurpose();
        Require(training == RelayTraffic.Minimum(exclusive, ready with { TotalSteps = 1 }));
        // Four disjoint packed frames and two optimizer steps.
        var packed = RelayTraffic.Minimum(job with { SequencesPerStep = 2 },
            ready with { TotalSteps = 2, InputPositions = 4 * work.ChunkTokens });
        Require(packed == RelayTraffic.Minimum(exclusive with { SequencesPerStep = 2 },
            ready with { TotalSteps = 2, InputPositions = 4 * work.ChunkTokens }));
        Require(packed.FinalBytes > 2 * training.FinalBytes);
        Require(!packed.Fits([false, false], 2 * (training.IntermediateBytes + training.FinalBytes)));

        long Exchange(DecoderRequest request, DecoderReply reply) =>
            DecoderCodec.Encode(request, bytes == 2).Length + DecoderCodec.Encode(reply, compact: bytes == 2).Length +
            2L * PeerLink.SocketHeader;
    }

    private static void CheckRoutes()
    {
        var model = new HubRevision("test/weights", new string('a', 40), false, new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = 12, HiddenSize = 576, IntermediateSize = 1536,
            NumAttentionHeads = 9, NumKeyValueHeads = 3, MaxPositionEmbeddings = 4096, VocabSize = 1024
        });
        var shape = model.Config.Shape;
        var job = new Workload(1024, 128, Frames: 8);
        var routing = new PlacementOptions(EstimatedInputTokens: 600);
        var policy = new LanguageOptions { MaxRelayMiB = 1, MaxHourlyRelayMiB = 16 };
        using var routes = new RecentRoutes(Options.Create(policy));
        var a = new WorkerOffer("a", 1L << 30, 20e9, 20e6, 0.001, Cached: false);
        var b = a with { Id = "b" };
        var c = a with { Id = "c", LinkBytesPerSecond = 10e6 };
        Require(PipelinePlanner.Fit(shape, job, [a, b], 0, routing, false, default).Placement?.Stages.Count == 2);
        Require(Place([a, b]).Stages.Count == 1);
        Require(Place([a, b], 2).Stages.Count == 2);
        routes.Observe("a", "b", true);
        routes.Record("a", "b", new LinkSample(3, 120, 10));
        Require(routes.Direct("b", "a") && Place([a, b]).Stages.Count == 2);
        routes.Observe("b", "a", false);
        Require(!routes.Direct("a", "b") && routes.Find("a", "b") == null);
        Require(Place([a, b]).Stages.Count == 1);
        routes.Observe("a", "c", true);
        Require(Place([a, b, c], 2).Stages.Select(s => s.Worker).ToHashSet().SetEquals(["a", "c"]));
        // The only viable disk layout still merits a direct connection attempt.
        long disk = PipelinePlanner.DiskBytes(shape, job, new(0, shape.Layers)) * 3 / 4;
        var limited = new[] { a with { CacheLimitBytes = disk }, b with { CacheLimitBytes = disk } };
        Require(Place(limited).Stages.Count == 2);
        // An explicit one-node request can still be met by reloading its projection groups.
        var solo = DecoderPlacement.Fit(model, job, limited, 1, routing, false, policy, routes.Direct, default);
        Require(solo is { Placement.Stages.Count: 1, Workload.PhaseWeights: true });
        policy.AllowWeightPhases = false;
        Require(DecoderPlacement.Fit(model, job, limited, 1, routing, false, policy, routes.Direct, default)
            .Placement == null);
        Require(Place(limited).Stages.Count == 2);

        PipelinePlacement Place(WorkerOffer[] workers, int requested = 0) =>
            DecoderPlacement.Fit(model, job, workers, requested, routing, false, policy, routes.Direct, default)
                .Placement ?? throw new InvalidOperationException("Lost a feasible plan.");
    }
}
