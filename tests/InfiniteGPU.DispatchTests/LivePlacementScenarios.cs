using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed record PlacedRank(Guid Id, int Order, int Count, int Attempts, string Spec, string Parameters,
        string? Price, int Items, int Live);

    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<PlacedRank>> PlacedRanks =
        EF.CompileAsyncQuery((AppDbContext context, Guid id) =>
            context.Subtasks.AsNoTracking().Where(s => s.TaskId == id)
                .OrderBy(s => s.ShardIndex).Take(9).Select(s => new PlacedRank(s.Id, s.ShardIndex, s.ShardCount,
                    s.PriorAttempts, s.ExecutionSpecJson, s.Params, s.Task.PricingJson,
                    s.Task.Items.Count(i => i.ResultSubtaskId == s.Id),
                    s.ExecutionLeases.Count(l => l.ReleasedAtUtc == null))));

    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<int>> HistoricalLeases =
        EF.CompileAsyncQuery((AppDbContext context, Guid id, CancellationToken ct) =>
            context.ExecutionLeases.IgnoreQueryFilters().Count(l => l.Subtask.TaskId == id && l.ReleasedAtUtc != null));

    public async Task LivePlacementAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        var service = database.Service(db);
        var config = new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = 8, HiddenSize = 512, IntermediateSize = 1024,
            NumAttentionHeads = 8, NumKeyValueHeads = 4, MaxPositionEmbeddings = 512, VocabSize = 8192,
            TieWordEmbeddings = true
        };
        var model = new HubRevision("synthetic/model", new string('b', 40), false, config);
        var work = new Workload(128, 16, 2, Frames: 3, ReturnToEmbedding: true, SourceWeightBytes: 4);
        const string input = "\"private text one\"\n\"private text two\"";
        var devices = new List<WorkerConnection>();

        async Task<Guid> RegisterAsync(string name, long disk)
        {
            // The desktop configures its cache in MiB. Exercise sub-MiB limits through
            // actual free space after the same 0.8 disk safety factor as the worker offer.
            var hardware = Hardware(language: true);
            var pc = await ConnectAsync(db, name, hardware: hardware with
            {
                LanguageCacheBytes = Math.Max(1L << 20, disk),
                AvailableDiskBytes = disk < 1L << 20 ? checked((disk * 5 + 3) / 4) : hardware.AvailableDiskBytes
            });
            devices.Add(pc);
            LiveWorkers.Register(pc);
            return pc.Id;
        }

        async Task<(Guid Id, Guid Leader, string? Price)> CreateAsync(LayerRange[] layers, int requested, bool training,
            Workload? forecast = null)
        {
            var estimate = training ? work with { AdapterRank = 4, Frames = 2 } : forecast ?? work;
            var id = Guid.NewGuid();
            var job = new ClusterJob(id, model, estimate, layers, training ? 0 : 3, training ? 2 : 0,
                training ? .0001 : 0, 10, 1048576, SequencesPerStep: 2, JsonLines: !training, SequenceCount: training ? 1 : 2);
            var shape = config.Shape;
            var desc = layers.Select((range, i) => new LanguageStageDto(model.Repository, model.Commit, i,
                layers.Length, range.Start, range.Count, 8, PipelinePlanner.EstimateBytes(shape, estimate, range),
                PipelinePlanner.DiskBytes(shape, estimate, range), estimate.AdapterRank)).ToArray();
            var plan = new LanguagePlanDto(model.Repository, model.Commit, false, layers.Length, 128, 0, desc);
            var command = new LanguageTaskRequest { TaskId = id, Type = training ? TaskType.Train : TaskType.Inference,
                Model = model.Repository, Prompt = input, WorkerCount = requested, SequencesPerStep = 2, Epochs = 2 };
            var context = new RunContext();
            using var quotes = new FixtureTrainingQuotes(database.Clock, context);
            var store = new LanguageStore(db, database.Clock, scope: context, trainingPrices: quotes.Prices);
            var task = await store.InsertAsync(Requester, quotes.Accept(Requester, command, job.MaxTrainingSteps),
                new(plan, job, new Guid?[layers.Length], new DeferredPlacement(9, false, requested, false,
                    forecast != null ? work : null)), _ct);
            db.ChangeTracker.Clear();
            return (id, task.Subtasks.Single(s => s.ShardIndex == 0).Id, task.PricingJson);
        }

        async Task<PlacedRank[]> InspectAsync(Guid id, string? quote, int[] attempts, bool training, params int[] counts)
        {
            var rows = await PlacedRanks(db, id).ToArrayAsync(_ct);
            Require(rows.Length == counts.Length && rows[0].Items == (training ? 0 : 2) && quote != null);
            int next = 0;
            foreach (var rank in rows)
            {
                var job = Present(JsonSerializer.Deserialize<LanguageSpec>(rank.Spec, LanguageStore.Json)).Job;
                var source = Present(JsonSerializer.Deserialize<LanguageParameters>(rank.Parameters, LanguageStore.Json));
                Require(rank.Count == rows.Length && rank.Live == 1 && rank.Price == quote && rank.Attempts == attempts[rank.Order] &&
                    source.Prompt == (rank.Order == 0 ? input : null) && job.Workload.WeightBytes == 4 &&
                    job.Workload.Training == training && job.Workload.ChunkTokens == 16 && job.SequencesPerStep == 2 &&
                    job.Layers.Length == rows.Length && job.Layers[rank.Order] == new LayerRange(next, counts[rank.Order]));
                next += counts[rank.Order];
            }
            Require(next == 8);
            return rows;
        }

        try
        {
            var big = await RegisterAsync("available-alone", GiB);
            long first = PipelinePlanner.DiskBytes(config.Shape, work, new(0, 3));
            long second = PipelinePlanner.DiskBytes(config.Shape, work, new(3, 5));
            var a = await RegisterAsync("first", first);
            var b = await RegisterAsync("second", second);
            var sliced = work with { StreamWeights = true, PhaseWeights = true, SliceWeightRows = true };
        long minimum = PipelinePlanner.DiskBytes(config.Shape, sliced, new(0, 8));
        long partial = Math.Min(first, second) - 1;
        Require(minimum < partial);
        var shortDisk = await RegisterAsync("short", minimum - 1);
            var stale = await RegisterAsync("previous-protocol", GiB);
            Require(await db.Devices.Where(d => d.Id == stale && d.SupportsLanguage)
                .ExecuteUpdateAsync(b => b.SetProperty(d => d.ProtocolVersion, 2), _ct) == 1);
            var offers = await new LanguageStore(db, database.Clock).CandidatesAsync(Requester, "test/", 12, 10, _ct);
            Require(offers.Any(o => o.Id == big) && offers.All(o => o.Id != stale));
            var pending = await CreateAsync([new(0, 1), new(1, 4), new(5, 3)], 0, false);
            Require((await service.ReserveBatchAsync([stale], _ct)).Count == 0);
            database.Sql.Reset();
            database.Sql.CaptureSelectTag = "Dispatch.WaitingLanguage";
            var solo = (await service.ReserveBatchAsync([big], _ct)).Single();
            var reads = database.Sql.Statements;
            Require(reads.Count(s => s.StartsWith("-- Dispatch.WaitingLanguage", StringComparison.Ordinal)) == 1 &&
                reads.Count(s => s.StartsWith("-- Dispatch.Offers", StringComparison.Ordinal)) == 1 &&
                solo.Subtask.Id == pending.Leader && solo.Subtask.Params == "{}");
            await database.Sql.InspectPlanAsync("waiting cohort", db, _ct);
            await InspectAsync(pending.Id, pending.Price, [0], false, 8);
            Require(Present(await service.FailSubtaskAsync(Lease(solo), _ct)).WasReassigned);
            Require((await service.ReserveBatchAsync([a, b], _ct)).Count == 0);
            Advance(_limits.SweepSeconds + 1);
            Require((await service.ReserveBatchAsync([shortDisk], _ct)).Count == 0);
            var retry = await service.ReserveBatchAsync([b, a], _ct);
            Require(retry.Count == 2 && retry.All(g => g.Subtask.Id != solo.Subtask.Id));
            var updated = await InspectAsync(pending.Id, pending.Price, [1, 1], false, 3, 5);
            Require(await service.UpdateProgressAsync(Lease(solo), 90, _ct) == null);
            Require(Present(await service.FailSubtaskAsync(Lease(retry.Single(r => r.Subtask.ShardIndex == 0)), _ct)).WasReassigned);
            Advance(_limits.SweepSeconds + 1);
            Require((await service.ReserveBatchAsync([big], _ct)).Count == 1);
            var final = await InspectAsync(pending.Id, pending.Price, [2], false, 8);
            Require(final[0].Id != updated[0].Id && await HistoricalLeases(db, pending.Id, _ct) == 3);

            var fixedPair = await CreateAsync([new(0, 4), new(4, 4)], 2, true);
            var extra = await RegisterAsync("spare", GiB);
            Require((await service.ReserveBatchAsync([extra], _ct)).Count == 0);
            var pair = await service.ReserveBatchAsync([a, b], _ct);
            Require(pair.Count == 2);
            var trained = await InspectAsync(fixedPair.Id, fixedPair.Price, [0, 0], true, 3, 5);
            Require(trained[0].Id == fixedPair.Leader);
            Require(Present(await service.FailSubtaskAsync(Lease(pair.Single(r => r.Subtask.ShardIndex == 1)), _ct)).WasReassigned);
            Advance(_limits.SweepSeconds + 1);
            Require((await service.ReserveBatchAsync([extra], _ct)).Count == 0);
            var firstTwo = await RegisterAsync("two-layers", PipelinePlanner.DiskBytes(config.Shape, work, new(0, 2)));
            var lastSix = await RegisterAsync("six-layers", PipelinePlanner.DiskBytes(config.Shape, work, new(2, 6)));
            Require((await service.ReserveBatchAsync([lastSix, firstTwo], _ct)).Count == 2);
            var resumed = await InspectAsync(fixedPair.Id, fixedPair.Price, [0, 1], true, 2, 6);
            Require(resumed[0].Id == trained[0].Id && await HistoricalLeases(db, fixedPair.Id, _ct) == 2);
            // The old whole-archive threshold used to reject this machine. A valid phase
            // now fits. A later retry on a larger PC must discard the temporary fallback.
            var phased = await CreateAsync([new(0, 8)], 1, false);
            var partialDisk = await RegisterAsync("partial-archive", partial);
            var grant = (await service.ReserveBatchAsync([partialDisk], _ct)).Single();
            var streamed = (await InspectAsync(phased.Id, phased.Price, [0], false, 8)).Single();
            var staged = Present(JsonSerializer.Deserialize<LanguageSpec>(streamed.Spec, LanguageStore.Json));
            Require(staged.Job.Workload.PhaseWeights && staged.Language.DiskBytes == partial &&
                staged.Deferred?.Original == work);
            Require(Present(await service.FailSubtaskAsync(Lease(grant), _ct)).WasReassigned);
            Advance(_limits.SweepSeconds + 1);
            Require((await service.ReserveBatchAsync([extra], _ct)).Count == 1);
            var complete = (await InspectAsync(phased.Id, phased.Price, [1], false, 8)).Single();
            var resident = Present(JsonSerializer.Deserialize<LanguageSpec>(complete.Spec, LanguageStore.Json));
            Require(!resident.Job.Workload.PhaseWeights && resident.Deferred?.Original == null);

            // Validate both sides of the actual one-worker lower bound, including row slicing.
            var oneRow = await CreateAsync([new(0, 8)], 1, false);
            Require((await service.ReserveBatchAsync([shortDisk], _ct)).Count == 0);
            var exact = await RegisterAsync("one-row", minimum);
            Require((await service.ReserveBatchAsync([exact], _ct)).Count == 1);
            var minimal = (await InspectAsync(oneRow.Id, oneRow.Price, [0], false, 8)).Single();
            var selected = Present(JsonSerializer.Deserialize<LanguageSpec>(minimal.Spec, LanguageStore.Json));
            Require(selected.Job.Workload.SliceWeightRows && selected.Language.DiskBytes == minimum);
            // The forecast used the only small offer available when the request was priced.
            // A new PC arrives before the first grant and can keep the entire archive.
            var forecast = await CreateAsync([new(0, 8)], 1, false, sliced);
            var arrival = await RegisterAsync("present-at-grant", GiB);
            Require((await service.ReserveBatchAsync([arrival], _ct)).Count == 1);
            var assigned = (await InspectAsync(forecast.Id, forecast.Price, [0], false, 8)).Single();
            var fresh = Present(JsonSerializer.Deserialize<LanguageSpec>(assigned.Spec, LanguageStore.Json));
            Require(fresh.Job.Workload == work && fresh.Deferred?.Original == null);
            Console.WriteLine($"PASS disk phases {partial} B → full, row minimum {minimum} B, rejected {minimum - 1} B, " +
                "preview replaced by full archive at first grant.");
            Console.WriteLine($"PASS live grant 3 → 1 → 2 → 1, prior attempts, item links, private prompts, locked prices, " +
                $"one-byte storage shortage and LoRA fixed 2 workers 4+4 → 3+5 → 2+6. {reads.Length} SQL commands for first resize.");
        }
        finally
        {
            foreach (var worker in devices) LiveWorkers.Remove(worker);
        }
    }
}
