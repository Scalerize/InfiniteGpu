using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Features.Training.Domain;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed record SettlementState(TaskState Status, decimal Maximum, decimal? Charge,
        int Debits, decimal Debited, int Credits, decimal Paid);

    private static readonly Func<AppDbContext, string, Guid, CancellationToken, Task<SettlementState>> SettlementForRun =
        EF.CompileAsyncQuery((AppDbContext db, string owner, Guid id, CancellationToken ct) =>
            db.Tasks.Where(t => t.Id == id && t.UserId == owner)
                .Select(t => new SettlementState(t.Status, t.EstimatedCost, t.ChargedUsd, t.Withdrawals.Count,
                    t.Withdrawals.Sum(w => w.Amount), db.Earnings.Count(e => e.TaskId == t.Id),
                    db.Earnings.Where(e => e.TaskId == t.Id).Sum(e => e.Amount))).Single());

    private async Task TrainingAdmissionAsync(AppDbContext db, Guid key)
    {
        var card = new RateCard { GlobalMultiplier = .9m, CpuMultiplier = 1.2m, TrainingMultiplier = 1.5m, RamMultiplier = .6m };
        var accepted = card.Compute(2, 2 * GiB, 0, false, false, training: true);
        var cap = accepted.Maximum;
        var current = new RateCard { GlobalMultiplier = 2m }.Compute(2, 2 * GiB, 0, false, false, training: true);
        Require(cap < current.Maximum);
        await SetBalanceAsync(db, 10 * cap);
        Require(await db.ApiKeys.Where(k => k.UserId == Requester && k.Id == key)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.MonthlyLimitUsd, cap), _ct) == 1);

        var service = database.Service(db);
        var left = await ConnectAsync(db, "admission-train-left");
        var right = await ConnectAsync(db, "admission-train-right", Other);
        var scope = new RunContext { KeyId = key, Quote = accepted, Ceiling = cap - SmallestUsd };
        await RefusedAsync(402, () => RunAdmission.SaveAsync(db, TrainingJob(), current, scope, _ct));
        scope.Ceiling = cap;
        await RefusedAsync(409, () => RunAdmission.SaveAsync(db, TrainingJob(), current with { Limit = 3 }, scope, _ct));
        foreach (var invalid in new[]
        {
            accepted with { Profile = "gpu", VideoBytes = GiB },
            accepted with { Profile = "training-gpu", VideoBytes = GiB },
            accepted with { Profile = "unified" }, accepted with { VideoBytes = 1 },
            accepted with { Unit = "item" }, accepted with { TrainingSource = "unknown" },
            accepted with { TrainingSource = null }, accepted with { TrainingSource = "language" }
        })
            await RefusedAsync(409, () => RunAdmission.SaveAsync(db, TrainingJob(), invalid,
                new RunContext { KeyId = key, Quote = invalid }, _ct));
        var accelerator = TrainingJob();
        accelerator.RequiresGpu = true;
        await RefusedAsync(409, () => RunAdmission.SaveAsync(db, accelerator, accepted, scope, _ct));
        var crossed = TrainingJob();
        crossed.Subtasks.First().Cooperative = true;
        await RefusedAsync(409, () => RunAdmission.SaveAsync(db, crossed, accepted, scope, _ct));
        var decoder = accepted with { TrainingSource = "language" };
        await RefusedAsync(409, () => RunAdmission.SaveAsync(db, crossed, decoder, new RunContext(), _ct));
        await RefusedAsync(409, () => RunAdmission.SaveAsync(db, TrainingJob(), decoder, scope, _ct));
        await RefusedAsync(409, () => RunAdmission.SaveAsync(db, Jobs(1), accepted, scope, _ct));
        Require((await FinancialStateAsync(db)).Reserved == 0);

        // A canceled lease must not debit the funds after the next job reuses the full key limit.
        var canceled = TrainingJob();
        await RunAdmission.SaveAsync(db, canceled, current, scope, _ct);
        db.ChangeTracker.Clear();
        var original = Present(await service.ClaimNextSubtaskAsync(left.ProviderId, left.Id, _ct));
        Require(original.Subtask.TaskId == canceled.Id);
        Advance(10);
        var stale = CheckpointResult(original);
        Require(await service.CancelTaskAsync(canceled.Id, Requester, _ct));
        Require((await FinancialStateAsync(db)).Reserved == 0);

        var training = TrainingJob();
        await RunAdmission.SaveAsync(db, training, current, scope, _ct);
        db.ChangeTracker.Clear();
        Require(training.EstimatedCost == cap);
        Require(await service.CompleteSubtaskAsync(Lease(original), stale, _ct) == null);
        Require(await SettlementForRun(db, Requester, canceled.Id, _ct) is
            { Status: TaskState.Failed, Charge: null or 0, Debits: 0, Credits: 0 });
        Require((await FinancialStateAsync(db)).Reserved == cap);
        await RefusedAsync(429, () => RunAdmission.SaveAsync(db, TrainingJob(), current, scope, _ct));
        // Change all mutable rates after admission. The database snapshot remains authoritative.
        card.TrainingMultiplier = 10;
        card.GlobalMultiplier = 10;
        card.CpuMultiplier = 10;
        var starting = await FinancialStateAsync(db);
        var providers = await TestQueries.Balance(db, Provider, _ct) + await TestQueries.Balance(db, Other, _ct);
        for (int round = 0; round < 2; round++)
        {
            var a = Present(await service.ClaimNextSubtaskAsync(left.ProviderId, left.Id, _ct));
            var b = Present(await service.ClaimNextSubtaskAsync(right.ProviderId, right.Id, _ct));
            Require(a.Subtask.TaskId == training.Id && b.Subtask.TaskId == training.Id &&
                a.Subtask.ShardIndex >= 0 && b.Subtask.ShardIndex >= 0 && a.Subtask.ShardIndex != b.Subtask.ShardIndex);
            Advance(10);
            foreach (var grant in new[] { a, b })
            {
                if (round == 0)
                    Require(await service.CompleteSubtaskAsync(Lease(grant), CheckpointResult(grant, videoBytes: 1), _ct) == null);
                var report = CheckpointResult(grant);
                Require(!Present(await service.CompleteSubtaskAsync(Lease(grant), report, _ct)).TaskCompleted);
                Require(Present(await service.CompleteSubtaskAsync(Lease(grant), report, _ct)).Replay);
            }
            var provisional = await SettlementForRun(db, Requester, training.Id, _ct);
            Require(provisional is { Debits: 0, Credits: 0, Charge: null } && provisional.Maximum == cap);
            Require((await FinancialStateAsync(db)).Reserved == cap);
            var reducer = a.Subtask.ShardIndex == 0 ? left : right;
            var merge = Present(await service.ClaimNextSubtaskAsync(reducer.ProviderId, reducer.Id, _ct));
            Require(merge.Subtask.TaskId == training.Id && merge.Subtask.ShardIndex == -1);
            Advance(10);
            var combined = CheckpointResult(merge);
            var lease = Lease(merge);
            Require(await service.CompleteSubtaskAsync(lease, CheckpointResult(merge, videoBytes: 1), _ct) == null);
            var result = Present(await service.CompleteSubtaskAsync(lease, combined, _ct));
            Require(result.TaskCompleted == (round == 1));
            Require(Present(await service.CompleteSubtaskAsync(lease, combined, _ct)).Replay);
        }
        var state = await SettlementForRun(db, Requester, training.Id, _ct);
        Require(state is { Status: TaskState.Completed, Debits: 6, Credits: 6, Charge: > 0 });
        Require(state.Charge == state.Debited && state.Debited <= cap && state.Maximum == cap && state.Paid <= state.Debited);
        var final = await FinancialStateAsync(db);
        Require(final.Reserved == 0 && starting.Balance - final.Balance == state.Debited && final.Spent == state.Debited);
        Require(await TestQueries.Balance(db, Provider, _ct) + await TestQueries.Balance(db, Other, _ct) == providers + state.Paid);
        Require(!await service.CancelTaskAsync(training.Id, Requester, _ct));
        // The month now includes the settled amount. It is not freed like a canceled reservation.
        await RefusedAsync(429, () => RunAdmission.SaveAsync(db, TrainingJob(), accepted, new RunContext { KeyId = key }, _ct));
        Console.WriteLine($"PASS 2 training rounds, 4 workers and 2 reductions with repeated completions. Charged {state.Debited} at most {cap}.");
        Console.WriteLine("PASS unqualified training profiles rejected before hold and invalid worker or reducer accelerator reports rejected before settlement.");
        await TrainingWeightsAsync(db, left, right, synchronous: false);
        await TrainingWeightsAsync(db, left, right, synchronous: true);
    }

    private async Task TrainingWeightsAsync(AppDbContext db, WorkerConnection left, WorkerConnection right, bool synchronous)
    {
        // Five examples split as 2+3 across four local epochs then one, or 2+2 then a
        // single remaining example in synchronous SGD. The two reducers always share 10%.
        var training = synchronous ? TrainingJob(1, 1, 4) : TrainingJob(5, 4);
        int epochs = synchronous ? 1 : 5;
        var card = new RateCard();
        var price = card.Compute(epochs, 2 * GiB, 0, false, false, training: true);
        await RunAdmission.SaveAsync(db, training, price, new RunContext(), _ct);
        db.ChangeTracker.Clear();
        var service = database.Service(db);
        decimal[][] expected = synchronous ? [[.36m, .36m], [.18m]] : [[.288m, .432m], [.072m, .108m]];
        var weights = new Dictionary<Guid, decimal>();
        var workers = new[] { left, right };
        for (int round = 0; round < expected.Length; round++)
        {
            var assigned = new WorkerConnection[expected[round].Length];
            foreach (var worker in workers.Take(assigned.Length))
            {
                var grant = Present(await service.ClaimNextSubtaskAsync(worker.ProviderId, worker.Id, _ct));
                var job = grant.Subtask;
                Require(job.TaskId == training.Id && job.ShardCount == assigned.Length && job.ShardIndex >= 0);
                assigned[job.ShardIndex] = worker;
                decimal weight = expected[round][job.ShardIndex];
                weights.Add(job.Id, weight);
                Advance(10);
                Require(await service.CompleteSubtaskAsync(Lease(grant),
                    CheckpointResult(grant, 5, extraSample: true), _ct) == null);
                var report = CheckpointResult(grant, 5, active: (double)(weight * epochs * card.TrainingSecondsPerStep));
                Require(!Present(await service.CompleteSubtaskAsync(Lease(grant), report, _ct)).TaskCompleted);
                Require(Present(await service.CompleteSubtaskAsync(Lease(grant), report, _ct)).Replay);
            }
            workers = assigned;
            var reducer = workers[0];
            var merge = Present(await service.ClaimNextSubtaskAsync(reducer.ProviderId, reducer.Id, _ct));
            Require(merge.Subtask.TaskId == training.Id && merge.Subtask.ShardIndex == -1);
            Advance(10);
            var result = Present(await service.CompleteSubtaskAsync(Lease(merge), CheckpointResult(merge, 5), _ct));
            Require(result.TaskCompleted == (round == expected.Length - 1));
            weights.Add(merge.Subtask.Id, .05m);
        }
        var receipt = Present(await new TaskEvidence(db, new RunContext()).ReceiptAsync(Requester, training.Id, _ct));
        Require(receipt.Lines.Count == weights.Count && receipt.Lines.Sum(l => l.Weight) == 1m);
        Require(receipt.Lines.All(l => l.Weight == weights[l.SubtaskId]));
        foreach (var line in receipt.Lines.Where(l => l.Phase == "training"))
            Require(line.Speed == 1m,
                $"Expected unit training speed for weight {line.Weight}, work {line.NormalizedSeconds}, active {line.ActiveSeconds}, speed {line.Speed}.");
        Require(receipt.Lines.Where(l => l.Phase == "training-aggregate").Sum(l => l.Weight) == .10m);
        var state = await SettlementForRun(db, Requester, training.Id, _ct);
        Require(state.Charge == state.Debited && state.Debited <= price.Maximum && state.Paid <= state.Debited);
        Console.WriteLine($"PASS {(synchronous ? "partial synchronous batch" : "local-SGD 4+1 epochs")}, verified worker shares and fixed 10% reduction pool.");
    }

    private Entity.Task TrainingJob(int epochs = 2, int localEpochs = 1, int? globalBatch = null)
    {
        var training = Jobs(2, type: TaskType.Train);
        training.RequiredDiskBytes = 2 * GiB;
        var strategy = globalBatch.HasValue ? TrainingShardPlanner.SynchronousSgd : TrainingShardPlanner.LocalSgd;
        var round = TrainingShardPlanner.FirstRound(epochs, localEpochs, strategy, globalBatch ?? 0, training.Id);
        foreach (var job in training.Subtasks)
        {
            var spec = new TrainingExecutionSpec
            {
                RunMode = "training", OnnxModelUrl = Model, OptimizerModelUrl = Model, CheckpointUrl = Model,
                TrainConfig = new SubtaskDto.ExecutionSpecDto.TrainConfigDto
                {
                    Epochs = epochs, BatchSize = globalBatch ?? 0, LearningRate = .01m,
                    Distributed = new DistributedTrainingOptionsDto
                    {
                        Enabled = true, WorkerCount = 2, AggregationStrategy = strategy, LocalEpochs = localEpochs
                    }
                },
                Shard = new SubtaskDto.ExecutionSpecDto.ShardDescriptorDto { Index = job.ShardIndex, Count = 2, Fraction = .5m },
                TrainingRound = round
            };
            job.ExecutionSpecJson = spec.Serialize();
        }
        return training;
    }

    private SubmitResultDto CheckpointResult(Assignment grant, int samples = 4, bool extraSample = false, double active = 5,
        Func<TrainingCheckpointReportDto, TrainingCheckpointReportDto>? alter = null, long workingBytes = GiB,
        long videoBytes = 0)
    {
        var job = grant.Subtask;
        var spec = Present(JsonSerializer.Deserialize<TrainingExecutionSpec>(job.ExecutionSpecJson, JsonSerializerOptions.Web));
        var round = spec.TrainingRound;
        var shard = job.ShardIndex;
        var name = shard < 0 ? "aggregate" : $"worker-{shard}";
        int size = shard < 0 ? 0 : TrainingShardPlanner.ComputeRange(round, samples, shard, job.ShardCount).Count;
        var steps = shard < 0 ? default : TrainingShardPlanner.ComputeSteps(size, round.EpochCount, spec.BatchSize, spec.Accumulation);
        var training = shard < 0
            ? TrainingBarrier.Summarize(round, job.ShardCount, spec.BatchSize, spec.Accumulation, round.Workers, new string('A', 64), 100)
            : new TrainingCheckpointReportDto
            {
                RoundIndex = round.Index, ShardIndex = shard,
                Encoding = job.ShardCount == 1 && !round.IsSynchronous
                    ? TrainingCheckpointEncoding.Complete : TrainingCheckpointEncoding.TrainableParameters,
                SampleCount = size + (extraSample ? 1 : 0), TotalSampleCount = samples, BatchCount = steps.Batches,
                OptimizerSteps = steps.OptimizerSteps, MeanLoss = .1,
                GraphSha256 = new string('B', 64), SourceSha256 = round.ExpectedSourceSha256 ?? new string('D', 64),
                WorkloadSha256 = new string('C', 64), CheckpointSha256 = new string('E', 64), CheckpointBytes = 96
            };
        if (alter != null) training = alter(training);
        return new SubmitResultDto
        {
            SubtaskId = job.Id, LeaseId = grant.LeaseId, CompletedAtUtc = database.Clock.GetUtcNow(),
            Metrics = new ExecutionMetricsDto
            {
                Device = "cpu", ComputeSeconds = active, DurationSeconds = 10, AcceleratorBytes = videoBytes,
                MemoryGBytes = (double)workingBytes / GiB, WorkingBytes = workingBytes
            },
            Outputs = new[]
            {
                new
                {
                    tensorName = "updated_weights", payloadType = "Binary", format = "ckpt", training,
                    fileUrl = ArtifactReference.Create(job.TaskId, job.Id, TaskUploadFileType.CheckpointShard, name, "ckpt")
                }
            }
        };
    }
}
