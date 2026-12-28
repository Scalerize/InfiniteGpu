using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using LeaseCapacity = InfiniteGPU.Desktop.Services.LeaseCapacity;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private void CheckProjectionBudget(WorkerOffers.Offer first, WorkerOffers.Offer second)
    {
        const long mib = 1L << 20;
        const long peak = 240 * mib;
        const long process = peak + 88 * mib;
        const long shared = 380 * mib;
        const long video = 80 * mib;
        Require(WorkerProfile.SafetyFactor == .8m);
        Require(ProcessBudget.ProjectionStageLimit(long.MinValue, long.MaxValue, long.MaxValue, true) == 0 &&
            ProcessBudget.ProjectionStageLimit(long.MaxValue, long.MinValue, long.MaxValue, true) == 0 &&
            ProcessBudget.ProjectionStageLimit(long.MaxValue, long.MaxValue, long.MinValue, false) == 0 &&
            ProcessBudget.ProjectionStageLimit(long.MaxValue, long.MaxValue, long.MaxValue, true) == long.MaxValue - 88 * mib);
        var task = new SubtaskDto
        {
            TaskType = TaskType.Inference,
            ExecutionSpec = new() { RunMode = "language-stage" },
            ResourceRequirements = new() { RamBytes = peak, DiskBytes = mib, SafetyFactor = .8m }
        };
        foreach (bool unified in new[] { false, true })
        foreach (var (ram, gpu, limit, permitted) in new[]
        {
            (shared, video, process, true),
            (shared, video - 1, process, false),
            (shared, video, process - 1, false),
            (shared - 1, video, process, !unified)
        })
        {
            var profile = (first with { Ram = ram, Video = gpu, ProcessLimit = limit, UnifiedMemory = unified })
                .LanguageProfile();
            var allowed = LeaseCapacity.Check(task, ram, GiB, gpu, unified, false);
            var adapter = ProcessBudget.ProjectionMiB(allowed.ProjectionBytes) * mib;
            Require((ProcessBudget.ProjectionBytes(limit, peak, adapter) >= 32 * mib) == permitted);
            Require((profile.ProjectionTimings != null && profile.ToOffer("", 2).CanProject(peak)) == permitted);
        }
        var offer = first.LanguageProfile().ToOffer("", 2);
        var json = JsonSerializer.SerializeToNode(offer, JsonSerializerOptions.Web)!.AsObject();
        Require(!json.ContainsKey("projectionStageLimit") && !json.ContainsKey("projectionTimings"));
        json["projectionStageLimit"] = long.MaxValue;
        json["projectionTimings"] = JsonSerializer.SerializeToNode(offer.ProjectionTimings, JsonSerializerOptions.Web);
        Require(json.Deserialize<WorkerOffer>(JsonSerializerOptions.Web) is
            { ProjectionStageLimit: 0, ProjectionTimings: null });
        Require(!(offer with { ProjectionStageLimit = long.MaxValue }).CanProject(peak));
        Require(!(offer with { ProjectionStageLimit = long.MinValue }).CanProject(peak));

        var config = new DecoderConfig
        {
            ModelType = "llama", HiddenSize = 512, IntermediateSize = 1024, NumHiddenLayers = 2,
            NumAttentionHeads = 8, NumKeyValueHeads = 8, MaxPositionEmbeddings = 256,
            VocabSize = 4096, TieWordEmbeddings = false
        };
        var model = new HubRevision("test/model", new string('b', 40), false, config);
        var policy = new LanguageOptions { MaxWorkers = 4, OfferLimit = 4, FrameMiB = 1,
            MaxRelayMiB = 8, MaxHourlyRelayMiB = 8 };
        var rates = new RateCard { GpuMultiplier = 5, NpuMultiplier = 7 };
        foreach (bool training in new[] { false, true })
        {
            var job = new Workload(128, 16, AdapterRank: training ? 4 : 0) { TrainingOnly = training };
            long bytes = PipelinePlanner.EstimateBytes(config.Shape, job, new(0, 2));
            long required = (long)decimal.Ceiling((bytes + 64 * mib) / .8m);
            var fast = new ProjectionTiming(450_000, 20_000, 20_000);
            var cpu = new ProjectionTiming(100_000, 120_000, 120_000);
            var other = second.LanguageProfile().ToOffer("", 2) with
            {
                ProjectionTimings = new(4, 512, 16, cpu, cpu, cpu)
            };
            string Pick(long available, WorkerOffer alternative)
            {
                var optimal = (first with { Ram = available, Video = video, UnifiedMemory = true }).LanguageProfile()
                    .ToOffer("", 2) with { ProjectionTimings = new(4, 512, 16, fast, fast, fast) };
                WorkerOffer[] offers = [optimal, alternative];
                Require(optimal.MemoryBytes >= bytes && optimal.ProjectionStageLimit > job.RuntimeBytes);
                var attempt = DecoderPlacement.Fit(model, job, offers, 1, new(1, 16), false, policy, null, _ct);
                var placement = Present(attempt.Placement);
                var stage = placement.Stages.Single();
                Require(stage.PeakBytes == bytes && attempt.Workload == job);
                var parts = LanguageStages.Describe(model, job, placement.Stages, offers);
                var plan = new LanguagePlanDto(model.Repository, model.Commit, false, 2, job.ContextTokens, 0, parts);
                var price = training ? rates.Compute(2, parts.Single().PeakBytes, 0, false, false, true, "language") :
                    plan.Inference(rates, 1);
                var reference = training ? rates.Compute(2, bytes, 0, false, false, true, "language") :
                    rates.Tokens(job.ContextTokens, 1, bytes);
                Require(price.Freeze() == reference.Freeze());
                return stage.Worker;
            }
            Require(Pick(required, other) == offer.Id);
            Require(Pick(required - 1, other) == other.Id);
            // A second host can fit this stage even if it cannot accelerate every larger partition.
            var contender = new ProjectionTiming(500_000, 50_000, 50_000);
            Require(Pick(required - 1, other with { ProjectionStageLimit = bytes,
                ProjectionTimings = new(4, 512, 16, contender, contender, contender) }) == other.Id);
        }
        Console.WriteLine("PASS projection memory limits, desktop lease parity, GPU and UMA, one rerank for decoder and LoRA, price intact.");
    }
}
