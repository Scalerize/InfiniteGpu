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
    internal static void CheckTensorTraining()
    {
        var config = new DecoderConfig
        {
            ModelType = "llama", HiddenSize = 64, IntermediateSize = 96, NumHiddenLayers = 2,
            NumAttentionHeads = 2, NumKeyValueHeads = 1, MaxPositionEmbeddings = 64,
            VocabSize = 128, TieWordEmbeddings = true, TorchDtype = "bfloat16"
        };
        var shape = config.Shape;
        var model = new HubRevision("test/model", new string('b', 40), false, config);
        var work = new Workload(32, 8, AdapterRank: 4, Frames: 2, ReturnToEmbedding: true, SourceWeightBytes: 2)
            { TrainingOnly = true };
        var policy = new LanguageOptions { MaxWorkers = 4, OfferLimit = 4, FrameMiB = 1, MaxRelayMiB = 8, MaxHourlyRelayMiB = 8 };
        var routing = new PlacementOptions(4, 5) { AllowTensorSlices = true };
        var profiles = Enumerable.Range(0, 15).Select(i =>
            new WorkerProfile(Guid.NewGuid(), 4 * GB, 4 * GB, GB, GB, 10, 100, 1, null, i >= 4)
                { SupportsTensorTraining = i >= 8 }).ToArray();
        var offers = WorkerProfile.Window(profiles, 4).Select(p => p.ToOffer("", shape.Layers)).ToArray();
        Require(offers.Length == 12 && offers.Count(o => o.SupportsTensorWork(work)) == 4);
        Require(DecoderPlacement.MinimumProtocol(shape, work, false) == 3 &&
            DecoderPlacement.Online(shape, work, offers, false) == 12);
        Require(DecoderPlacement.MinimumProtocol(shape, work, true) == 5 &&
            DecoderPlacement.Online(shape, work, offers, true) == 4);
        var inference = work with { TrainingOnly = false, InferenceOnly = true };
        Require(DecoderPlacement.MinimumProtocol(shape, inference, true) == 4 &&
            DecoderPlacement.Online(shape, inference, offers, true) == 8);
        PlacementAttempt Fit(WorkerOffer[] candidates, int count) =>
            DecoderPlacement.Fit(model, work, candidates, count, routing, false, policy, null, default);
        Require(Fit(offers[..11], 4).Placement == null);
        Require(Fit(offers[..4], 2).Placement?.Stages.All(s => s.Layers.Slice == null) == true);
        var fit = Fit(offers, 4);
        Require(fit.Placement?.Stages.Count == 4 && fit.Workload.ChunkTokens == work.ChunkTokens);
        var stages = fit.Placement!.Stages;
        var selected = stages.Select(s => s.Layers).ToArray();
        Require(stages.All(s => offers.Single(o => o.Id == s.Worker).SupportsTensorTraining &&
            s.Layers.Slice is { TokenCount: 0 }));
        // A missing participant cannot be dropped from an admitted collective. Replan
        // every interval from the checkpoint with a newly authorized group instead.
        var capable = offers.Where(o => o.SupportsTensorWork(work)).ToArray();
        Reject(() => TensorSlice.ValidateGroup(shape, work, selected[..3]));
        var limited = capable.Select((pc, i) => i switch
        {
            0 => pc with { MemoryBytes = work.RuntimeBytes },
            1 => pc with { LinkBytesPerSecond = pc.LinkBytesPerSecond / 4, MemoryBytes = GB },
            2 => pc with { CacheLimitBytes = GB },
            _ => pc
        }).ToArray();
        Require(Fit(limited, 4).Placement == null);
        var revised = Fit(limited, 3);
        Require(revised.Placement is { Stages.Count: 3 } && revised.Placement.Stages.All(stage =>
            stage.Layers.Slice is { Count: 3 } && stage.Worker != limited[0].Id &&
            stage.PeakBytes <= limited.Single(o => o.Id == stage.Worker).MemoryBytes));
        TensorSlice.ValidateGroup(shape, revised.Workload, revised.Placement!.Stages.Select(s => s.Layers).ToArray());
        limited[1] = limited[1] with { CacheLimitBytes = 1 };
        Require(Fit(limited, 3).Placement == null);
        var noRelay = new LanguageOptions { MaxWorkers = 4, OfferLimit = 4, FrameMiB = 1, MaxRelayMiB = 0, MaxHourlyRelayMiB = 8 };
        var directOnly = capable.Select(o => o with { DirectLanguage = true }).ToArray();
        PlacementAttempt Route(WorkerOffer[] workers) =>
            DecoderPlacement.Fit(model, work, workers, 4, routing, false, noRelay, (_, _) => true, default);
        Require(Route(directOnly).Placement is { Stages.Count: 4 });
        directOnly[2] = directOnly[2] with { DirectLanguage = false };
        Require(Route(directOnly).Placement == null && Fit(directOnly, 4).Placement is { Stages.Count: 4 });
        var described = LanguageStages.Describe(model, fit.Workload, stages, offers);
        Require(described.All(s => s.Tensor is { MinimumProtocol: 5, GradientReduction: "sum", ProjectionReduction: "sum" }));
        Require(described.Sum(s => s.Tensor!.Heads) == shape.Heads &&
            described.Sum(s => s.Tensor!.Neurons) == shape.Expansion);
        var queued = PipelinePlanner.WaitingStages(shape, work, [], 4, 4).Select(s => s.Layers).ToArray();
        TensorSlice.ValidateGroup(shape, work, queued);
        var job = new ClusterJob(Guid.NewGuid(), model, fit.Workload, selected, 0, 2, .01, 4, 1 << 20, SequencesPerStep: 2);
        job.ValidatePurpose();
        (job with { Resume = true }).ValidatePurpose();
        Reject(() => (job with { Epochs = 0 }).ValidatePurpose());
        Reject(() => (job with { MaxNewTokens = 1 }).ValidatePurpose());
        Reject(() => (job with { LearningRate = double.NaN }).ValidatePurpose());
        Reject(() => (job with { FrameLimit = (int)job.MaximumFrameBytes() - 1 }).ValidatePurpose());
        Reject(() => TensorSlice.ValidateGroup(shape, work with { TrainingOnly = false }, queued));
        var replay = work with { CheckpointActivations = true };
        TensorSlice.ValidateGroup(shape, replay, queued);
        Require(queued.All(range => PipelinePlanner.EstimateBytes(shape, replay, range) <
            PipelinePlanner.EstimateBytes(shape, work, range)));
        for (int i = 0; i < selected.Length; i++)
        {
            var definition = new StageDefinition(config, fit.Workload, selected[i]);
            Require(TensorTraining.OwnsCheckpoint(definition) == (i == 0));
            var record = LanguageStages.Create(job, described[i], null, DateTime.UnixEpoch);
            Require(record.OnnxModelBlobUri!.Contains(LanguageStageDto.TensorMarker));
        }

        // A 512-rank adapter cannot be copied as a single control message even for a modest decoder.
        var large = shape with { Width = 1024, HeadWidth = 512 };
        int tiles = TensorTraining.Tiles(large, 512) / shape.Layers;
        Require(tiles > 1 && TensorTraining.TileBytes(large, 512) + DecoderPayload.FrameOverhead <= 1 << 20);
        for (int layer = 0; layer < large.Layers; layer++)
        {
            int cursor = 0;
            for (int index = 0; index < tiles; index++)
            {
                var tile = TensorTraining.Tile.At(large, 512, queued[0].Slice!, layer * tiles + index);
                Require(tile.Layer == layer && tile.Start == cursor && tile.Rows > 0 &&
                    tile.Elements * sizeof(float) + DecoderPayload.FrameOverhead <= 1 << 20);
                cursor += tile.Rows;
            }
            Require(cursor == 512);
        }

        var attention = new StageDefinition(config, work, queued[1]);
        var feedOnly = new StageDefinition(config, work, queued[^1]);
        var forward = new DecoderRequest(DecoderOp.TensorTrainAttention, Guid.NewGuid(),
            Activations: new float[64 * 5], SequenceLengths: [3, 2]);
        Require(DecoderPayload.ValidateFollower(attention, forward) == 5);
        Reject(() => DecoderPayload.ValidateFollower(feedOnly, forward));
        Reject(() => DecoderPayload.ValidateFollower(attention, forward with { Tokens = [1] }));
        Reject(() => DecoderPayload.ValidateFollower(attention, forward with { SequenceLengths = [3, 3] }));
        Reject(() => DecoderPayload.ValidateFollower(attention, forward with { Op = DecoderOp.TensorInput }));
        var write = new DecoderRequest(DecoderOp.TensorWriteGradient, forward.Session,
            Activations: new float[4 * (64 * 2 + 32 + 32)]);
        Require(DecoderPayload.ValidateFollower(attention, write) == 0);
        Reject(() => DecoderPayload.ValidateFollower(feedOnly, write));
        Reject(() => DecoderPayload.ValidateFollower(attention, write with { Position = 2 }));
        Reject(() => DecoderPayload.ValidateFollower(attention, write with { Activations = [1] }));
        Reject(() => DecoderPayload.ValidateFollower(attention, write with { Op = DecoderOp.Restore }));
        foreach (bool direct in new[] { false, true })
        foreach (int bytes in new[] { 4, 2 })
            TrainingReceipts(job with { Layers = queued, Workload = work with { WeightBytes = bytes } }, direct);
        Console.WriteLine("PASS LoRA v5 placement, protocol windows, bounded gradients, receipts and relay budgets.");
    }

    private static void TrainingReceipts(ClusterJob job, bool direct)
    {
        const int steps = 2, positions = 10, width = 64, layers = 2;
        int bytes = job.Workload.WeightBytes;
        int header = direct ? PeerLink.DirectHeader : PeerLink.SocketHeader;
        var reports = new WorkerResult[job.Layers.Length];
        var links = new PeerLink.Traffic[reports.Length - 1];
        long sent = 0, received = 0, minimum = 0, estimate = 0, attentionCost = 0;
        for (int i = 1; i < reports.Length; i++)
        {
            bool attention = i == 1;
            int passes = (attention ? 2 : 1) * layers;
            int calls = steps * (2 * passes + 2 + (attention ? 2 * layers : 0));
            long elements = positions * 2L * width * passes + (attention ? steps * layers * 4 * (128 + 32 + 32) : 0);
            long lengths = attention ? steps * 2 * sizeof(int) * layers : 0;
            long upload = (PeerLink.RequestBytes + header) * calls + elements * bytes + lengths;
            long download = (PeerLink.ReplyBytes + header) * calls + elements * bytes;
            sent += upload;
            received += download;
            minimum += (PeerLink.RequestBytes + PeerLink.ReplyBytes + 2 * PeerLink.SocketHeader) * calls +
                PeerLink.SocketHeader + 2 * elements * bytes;
            if (attention) attentionCost = minimum;
            estimate += 2 * elements * (sizeof(float) - bytes) +
                (attention ? positions * layers * sizeof(int) : 0);
            reports[i] = new WorkerResult(i, steps, 1, calls, download, upload + header, positions, null, null, null,
                null, 0, direct ? 1 : 0);
            links[i - 1] = new(direct, direct ? 0 : calls, direct ? 0 : upload + header, direct ? 0 : download);
        }
        int perFrame = 3 + layers * 2 * (bytes == 2 ? 3 : 2);
        reports[0] = new(0, steps, 1, steps * (perFrame + 2 + 2 * layers), sent, received, positions, null, 2, 1,
            null, 0, direct ? links.Length : 0);
        void Validate(WorkerResult[] results, int progress = steps) =>
            ExecutionRoom.ValidateGroup(job, steps, progress, results, links);
        Validate(reports);
        Reject(() => Validate(reports, 1));
        Reject(() => Validate([reports[0] with { Calls = reports[0].Calls - 1 }, .. reports[1..]]));
        Reject(() => Validate([reports[0], reports[1] with { Calls = reports[1].Calls - 1 }, .. reports[2..]]));
        Reject(() => Validate([reports[0] with { ReceivedBytes = received - 1 },
            reports[1] with { SentBytes = reports[1].SentBytes - 1 }, .. reports[2..]]));
        var floor = RelayTraffic.Minimum(job, new(1, 1, 1, 1, 1, 0, steps) { InputPositions = positions });
        var forecast = RelayTraffic.Estimate(job.Model.Config.Shape, job.Workload, new(4, 5), job.Layers);
        Require(floor.Fits([false, false, false], minimum) && !floor.Fits([false, false, false], minimum - 1));
        Require(forecast.Fits([false, false, false], minimum + estimate) &&
            !forecast.Fits([false, false, false], minimum + estimate - 1));
        Require(floor.Fits([true, true, true], 0) && !floor.Fits([true, true, false], 0));
        Require(floor.Fits([false, true, true], attentionCost) && !floor.Fits([false, true, true], attentionCost - 1));
        Require(floor.Fits([true, false, false], minimum - attentionCost) &&
            !floor.Fits([true, false, false], minimum - attentionCost - 1));
        Reject(() => floor.Fits([false, true], minimum));
    }
}
