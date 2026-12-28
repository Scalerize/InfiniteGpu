using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static readonly ProjectionTiming SlowProjection = new(450_000, 900_000, 900_000);
    private static readonly ProjectionTiming QuickProjection = new(450_000, 30_000, 20_000);
    private static readonly ProjectionTiming Single = new(50_000, 600_000, 20_000);

    private async Task ProjectionOffersAsync()
    {
        await using var db = database.Open();
        var forward = new ProjectionTimingsDto(4, 512, 16, QuickProjection, SlowProjection, Single);
        var gradient = forward with { Forward = new(100_000, 250_000, 230_000), Backward = QuickProjection };
        var baseline = Hardware(execution: "gpu", language: true, tops: 1) with
        {
            SupportsPipelines = true, PipelineRuntime = PipelineBundle.Runtime,
            MemoryBandwidthGBps = 5, GpuEstimatedTops = 20
        };
        var engines = Present(baseline.Engines);
        var fast = baseline with { Engines = engines with { ProjectionTimings = forward } };
        var reverse = baseline with
        {
            Engines = engines with { ProjectionTimings = gradient },
            MemoryBandwidthGBps = 8, CpuEstimatedTops = 6, GpuEstimatedTops = 2
        };
        foreach (var invalid in new[]
        {
            forward with { Rows = 113 }, forward with { WeightBytes = 8 }, forward with { Width = 8192 },
            forward with { Single = default }, forward with { Forward = QuickProjection with { Cpu = -1 } },
            forward with { Backward = new(1, long.MaxValue, 1) }
        })
            Require(!invalid.Valid && !WorkerEngines.Valid(baseline with
                { Engines = engines with { ProjectionTimings = invalid } }));
        Require(!WorkerEngines.Valid(fast with { Engines = Present(fast.Engines) with { LoraTraining = false } }) &&
            !WorkerEngines.Valid(fast with { Engines = Present(fast.Engines) with { AcceleratorsAllowed = false } }) &&
            !WorkerEngines.Valid(fast with { SupportsLanguage = false }) &&
            !WorkerEngines.Valid(fast with { GpuEstimatedTops = null }));

        var a = await ConnectAsync(db, "native-forward", Provider, fast);
        var b = await ConnectAsync(db, "native-gradient", Provider, reverse);
        var remote = await ConnectAsync(db, "native-hybrid", Other, reverse);
        LiveWorkers.Register(a);
        LiveWorkers.Register(b);
        LiveWorkers.Register(remote);
        try
        {
            Guid[] ids = [a.Id, b.Id];
            var selection = new WorkerOffers.Request(WorkerOffers.Engine.Language, Requester, RunTarget.Network, 0, "");
            var rows = await WorkerOffers.ReadAsync(db, Now.AddMinutes(-1), [], selection, _ct, ids).ToArrayAsync(_ct);
            var offers = rows.Select(x => x.LanguageProfile().ToOffer("", 2)).ToArray();
            Require(offers.Length == 2 && offers.Single(x => x.Id == a.Id.ToString("N")).ProjectionTimings == forward &&
                offers.Single(x => x.Id == b.Id.ToString("N")).ProjectionTimings == gradient);
            var first = rows.Single(x => x.Id == a.Id);
            CheckProjectionBudget(first, rows.Single(x => x.Id == b.Id));
            Require((first with { ConnectionId = b.ConnectionId }).LanguageProfile().ProjectionTimings == null);

            var shape = new TransformerShape(2, 512, 1024, 8, 8, 64, 4096, 256, false, false, 10000, 1e-5);
            var run = new Workload(128, 16, Frames: 1);
            Guid Pick(Workload workload, WorkerOffer[] candidates) => Guid.Parse(PipelinePlanner.Plan(
                shape, workload, candidates, 1, new(1, 16)).Stages.Single().Worker);
            Require(Pick(run, offers) == a.Id);
            var training = run with { AdapterRank = 4, TrainingOnly = true };
            Require(Pick(training, offers) == b.Id);
            foreach (var target in new[] { RunTarget.Network, RunTarget.Personal, RunTarget.Mixed })
            {
                var other = target == RunTarget.Mixed ? remote : b;
                var request = selection with { Target = target, Owner = target == RunTarget.Network ? Requester : Provider };
                var options = await WorkerOffers.ReadAsync(db, Now.AddMinutes(-1), [], request, _ct, [a.Id, other.Id])
                    .Select(item => item.LanguageProfile().ToOffer("", 2)).ToArrayAsync(_ct);
                Require(options.Length == 2 && Pick(run, options) == a.Id && Pick(training, options) == other.Id);
                // A faster warm kernel is still slower than CPU for the first upload.
                // Turning the same model into a long decode amortizes the upload.
                var costly = new ProjectionTiming(150_000, 900_000, 10_000);
                var cold = new ProjectionTimingsDto(4, 512, 16, costly, null, costly);
                var coldTest = options.Select(item => item with
                {
                    ProjectionTimings = item.Id == a.Id.ToString("N") ? cold :
                        gradient with { Single = gradient.Forward }
                }).ToArray();
                Require(Pick(run, coldTest) == other.Id && Pick(run with { Frames = 32 }, coldTest) == a.Id);
                Console.WriteLine($"PASS simulated {target} decoder and LoRA profile, first upload retains CPU, amortized DirectX wins after 32 frames.");

                // Two CPU alternatives cost 102 and 101 thousand ticks. A measured
                // 100k accelerator on the first worker beats both, even for one use.
                WorkerOffer[] Compare(ProjectionTiming measured, bool adjointOnly)
                {
                    var slower = new ProjectionTiming(101_000, 120_000, 120_000);
                    return options.Select(x =>
                    {
                        var timing = x.Id == a.Id.ToString("N") ? measured : slower;
                        var direct = adjointOnly ? slower : timing;
                        return x with { ProjectionTimings = new(4, 512, 16, direct, timing, direct) };
                    }).ToArray();
                }
                var close = new ProjectionTiming(102_000, 100_000, 100_000);
                var firstChoice = Compare(close, false);
                Require(Pick(run, firstChoice) == a.Id && Pick(training, Compare(close, true)) == a.Id);
                var longUpload = Compare(close with { Cold = 160_000 }, false);
                Require(Pick(run with { Frames = 32 }, longUpload) == other.Id &&
                    Pick(run with { Frames = 61 }, longUpload) == a.Id);
                var irregular = new TransformerShape(2, 576, 1536, 9, 3, 64, 4096, 256, false, false, 10000, 1e-5);
                Require(PipelinePlanner.Plan(irregular, run with { ChunkTokens = 8 }, firstChoice, 1, new(1, 8))
                    .Stages.Single().Worker == a.Id.ToString("N"));
                Console.WriteLine($"PASS simulated {target} measured 2% gain on forward and isolated gradient, 61 reuses and private probe buckets.");
            }
            var mixed = await new LanguageStore(db, database.Clock).CandidatesAsync(Provider, "", 128, 1, _ct,
                target: RunTarget.Mixed);
            var owner = mixed.Single(p => p.Id == a.Id);
            var publicHost = mixed.Single(p => p.Id == remote.Id);
            Require(owner is { Owned: true, MinimumHourly: 0 } && !publicHost.Owned);
            // Deliberately put the public offer first. The same latencies, storage and
            // measured projection rates must leave the personal machine ahead on a tie.
            var equal = publicHost with { ProjectionTimings = owner.ProjectionTimings };
            var tied = WorkerProfile.ForPlacement([equal, owner], "", 2);
            Require(tied.Length == 2 && Pick(run, tied) == a.Id && Pick(training, tied) == a.Id);
            Require(Pick(training, WorkerProfile.ForPlacement([publicHost, owner], "", 2)) == remote.Id);
            Console.WriteLine("PASS Mixed decoder and LoRA measured tie keeps the free owner, faster measured public adjoint can win.");
            Require(Pick(run with { WeightBytes = 2 }, offers) == b.Id);
            Require(Pick(run with { StreamWeights = true }, offers) == b.Id);
            Require(Pick(run with { ChunkTokens = 32 }, offers) == b.Id);
            var unproven = offers.Select(x => x with
                { ProjectionTimings = Present(x.ProjectionTimings) with { Backward = null } }).ToArray();
            Require(Pick(training, unproven) == b.Id && Pick(run, unproven) == a.Id);
            Console.WriteLine("PASS native CPU and DirectX estimates, cold upload, distinct forward and LoRA gradients, missing gradient, format, chunk, stream, consent, live connection and memory fallback.");

            // Whole decoder, pipeline, optimizer and compilation work cannot borrow GPU TOPS.
            foreach (var (type, language, pipeline, compile) in new[]
            {
                (TaskType.Inference, true, false, false), (TaskType.Train, true, false, false),
                (TaskType.Inference, false, true, false), (TaskType.Train, false, false, false),
                (TaskType.Inference, false, false, true)
            })
            {
                var job = Jobs(type: type);
                var stage = job.Subtasks.Single();
                stage.Cooperative = language;
                if (language) stage.BatchGroupId = job.Id;
                stage.Pipeline = pipeline;
                if (compile) stage.ExecutionSpecJson = """{"runMode":"compile"}""";
                stage.RequiredComputeTops = compile ? 0 : 5;
                db.Tasks.Add(job);
                await SaveAsync(db);
                var pairs = await DispatchQueries.Candidates(db, ids, stage.Id, "", Now, 128, 128, 8,
                    null, false, null).ToListAsync(_ct);
                await GraphRanking.ApplyAsync(db, pairs, false, Now.AddMinutes(-1), Now, _ct);
                Require(pairs.Count == (compile ? 2 : 1) &&
                    MatchPlanner.Select(pairs, 1).Single() is { DeviceId: var selected, Tops: 6, PinnedChip: null } &&
                    selected == b.Id);
            }
            Console.WriteLine("PASS true CPU headroom for decoder, LoRA, pipeline, ONNX training and compiler. Faster prohibited GPU never inflates the CPU minimum.");
        }
        finally
        {
            LiveWorkers.Remove(a);
            LiveWorkers.Remove(b);
            LiveWorkers.Remove(remote);
        }
    }
}
