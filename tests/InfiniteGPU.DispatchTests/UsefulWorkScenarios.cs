using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    internal async Task MeteringAsync()
    {
        var card = new RateCard();
        var cpu = card.Compute(1, 4 * GiB, 0, false, false);
        var cpuBatch = card.Compute(16, 64 * GiB, 0, false, false);
        Require(cpuBatch.Profile == cpu.Profile && cpuBatch.Maximum == cpu.Maximum * 16);
        Require(card.Compute(4, 33 * GiB, 0, false, false).Profile == "memory");
        Require(card.Compute(4, 12 * GiB, 0, false, false, training: true).Profile == "memory");
        var single = UsefulWork.Settle(cpu, [new Contribution(Guid.NewGuid(), new Meter("cpu", 2m, 2 * GiB, 0, false))])[0];
        var multiple = UsefulWork.Settle(cpuBatch, Enumerable.Range(1, 16)
            .Select(_ => new Contribution(Guid.NewGuid(), new Meter("cpu", 2m, 2 * GiB, 0, false))).ToArray());
        Require(multiple.All(l => l.Debit == single.Debit && l.Credit == single.Credit && l.Speed == single.Speed));
        var gpu = card.Compute(10, 4 * GiB, 12 * GiB, true, false);
        Require(gpu.Maximum == .00175m);
        var id = Guid.NewGuid();
        Line Settle(decimal active, long ram, long video) => UsefulWork.Settle(gpu,
            [new Contribution(id, new Meter("gpu", active, ram, video, false))])[0];
        Require(Settle(24, 4 * GiB, 12 * GiB).Credit == .0014m);
        Require(Settle(12, 4 * GiB, 12 * GiB).Credit == .0014875m);
        Require(Settle(6, 4 * GiB, 12 * GiB).Credit == .001575m);
        Require(Settle(12, 4 * GiB, 6 * GiB) is { Debit: .001575m, Credit: .00133875m });
        Require(Settle(0, 0, 0) is { ProviderShare: .80m, Factor: .70m });
        var cpuTokens = card.Tokens(3000, 500, GiB, cpuOnly: true);
        Require(cpuTokens is { Profile: "decoder-cpu", RamBytes: GiB, VideoBytes: 0, Maximum: .000255375m });
        var pipeline = Meter.Capture(new ExecutionMetricsDto
        {
            ComputeSeconds = 20, DurationSeconds = 25, WorkingBytes = GiB, AcceleratorBytes = GiB,
            SharedMemory = true, InputUnits = 2000, OutputUnits = 400
        }, "cpu", GiB, GiB, false, "pipeline", 1);
        Require(pipeline is { Shared: false, VideoBytes: 0, Input: 2000, Output: 400 });
        var text = UsefulWork.Settle(cpuTokens, [new Contribution(id, pipeline)])[0];
        Require(text is { Debit: .0001872m, Credit: .00015912m, Factor: 1m, VideoFraction: 0m,
            NormalizedSeconds: 20m, Speed: 1m, ProviderShare: .85m });
        CheckCapturedMemory(card);
        CheckDecoderMultipliers();
        CheckTrainingMemory(card);
        var custom = new RateCard { PromptTokensPerSecond = 100, GeneratedTokensPerSecond = 10 };
        var customQuote = custom.Tokens(300, 30, 8 * GiB, cpuOnly: true);
        custom.GeneratedTokensPerSecond = 200;
        var sequencePrices = UsefulWork.Settle(FrozenPrice.Restore(customQuote.Freeze()), [
            new Contribution(Guid.NewGuid(), new Meter("cpu", 1m, 2 * GiB, 0, false, 50, 5, Phase: "pipeline")),
            new Contribution(Guid.NewGuid(), new Meter("cpu", 3m, 2 * GiB, 0, false, 150, 15, Phase: "pipeline"))
        ]);
        Require(sequencePrices[0] is { Weight: .25m, NormalizedSeconds: 1m } &&
            sequencePrices[1] is { Weight: .75m, NormalizedSeconds: 3m });
        Require(sequencePrices.All(l => l is { RamFraction: .5m, Factor: .9m, ProviderShare: .85m }));
        for (int r = 0; r <= 20; r++)
        for (int g = 0; g <= 20; g++)
        {
            decimal last = 1, total = -1;
            for (int i = 1; i <= 300; i++)
            {
                var current = Settle(.25m * i, r * GiB, g * GiB);
                Require(current.Credit <= last && current.Debit <= gpu.Maximum &&
                    (total < 0 || current.Debit == total) && current.Credit <= current.Debit);
                last = current.Credit;
                total = current.Debit;
            }
        }
        var changes = new RateCard { GlobalMultiplier = .85m, GpuMultiplier = 1.1m, VideoMemoryMultiplier = .9m };
        var quoted = changes.Compute(10, GiB, GiB, true, false);
        var accepted = quoted.Freeze();
        changes.GlobalMultiplier = 1.4m;
        Require(quoted.Maximum == FrozenPrice.Restore(accepted).Maximum);
        Require(FrozenPrice.Restore(accepted).Maximum < changes.Compute(10, GiB, GiB, true, false).Maximum);
        Console.WriteLine("PASS 132300 speed/memory cases, frozen rates, token usage and published examples.");
        await SeedAsync();
        await using var db = database.Open();
        var service = database.Service(db);
        var first = await ConnectAsync(db, "metered-1");
        var second = await ConnectAsync(db, "metered-2", Other);
        var requester = await TestQueries.Balance(db, Requester, _ct);
        var initial = Jobs(2);
        var price = card.Compute(2, 2 * GiB, 0, false, false);
        await RunAdmission.SaveAsync(db, initial, price, new RunContext(), _ct);
        db.ChangeTracker.Clear();
        var a = await AcceptAsync(service, initial.Subtasks.First(), first);
        var b = await AcceptAsync(service, initial.Subtasks.Last(), second);
        Advance(10);
        var completed = Present(await service.CompleteSubtaskAsync(a, Result(a), _ct));
        Require(!completed.TaskCompleted && await TestQueries.Balance(db, Requester, _ct) == requester);
        var replacement = Present(await service.FailSubtaskAsync(b, _ct));
        Require(replacement.WasReassigned && replacement.Subtask.Id != b.SubtaskId);
        await ReplacedHistoryAsync(db, b, replacement.Subtask);
        Require(await service.CompleteSubtaskAsync(b, Result(b), _ct) == null);
        var c = await AcceptAsync(service, replacement.Subtask, first);
        Advance(10);
        var acceptedResult = Result(c);
        Require(Present(await service.CompleteSubtaskAsync(c, acceptedResult, _ct)).TaskCompleted);
        Require(Present(await service.CompleteSubtaskAsync(c, acceptedResult, _ct)).Replay);
        var left = await TestQueries.State(db, a.SubtaskId, _ct);
        var right = await TestQueries.State(db, c.SubtaskId, _ct);
        Require(left.Debit == right.Debit && left.Debit + right.Debit == price.Maximum * .8m);
        Require(left.Credit == left.Debit * .8m && right.Credit == left.Credit);
        Require(await TestQueries.Balance(db, Requester, _ct) == requester - left.Debit - right.Debit);
        Require(await HasPriorDevice(db, b.SubtaskId, second.Id, c.SubtaskId, _ct));
        var evidence = new TaskEvidence(db, new RunContext());
        Require(await evidence.TopologyAsync(Other, initial.Id, _ct) == null);
        Require(await new TaskEvidence(db, new RunContext { KeyId = Guid.NewGuid() })
            .TopologyAsync(Requester, initial.Id, _ct) == null);
        database.Sql.Reset();
        var topology = Present(await evidence.TopologyAsync(Requester, initial.Id, _ct));
        var commands = database.Sql.Statements.Length;
        var failed = topology.Nodes.Single(n => n.Incident == ExecutionIncident.Error);
        var recovered = topology.Nodes.Single(n => n.SubtaskId == c.SubtaskId);
        Require(commands == 2 && topology.Devices == 2 && topology.Nodes.Count == 3);
        Require(failed.SubtaskId == b.SubtaskId && failed.Pc != null && failed.Pc != recovered.Pc &&
            failed.ReplacedBy == recovered.SubtaskId && recovered.Predecessors.SequenceEqual([failed.SubtaskId]));
        Require(recovered.Pc == topology.Nodes.Single(n => n.SubtaskId == a.SubtaskId).Pc && recovered.Attempt == 2);
        database.Sql.Reset();
        var receipt = Present(await evidence.ReceiptAsync(Requester, initial.Id, _ct));
        Require(database.Sql.Statements.Length == 2 && receipt.Lines.Count == 2 &&
            receipt.Lines.All(l => l.SubtaskId != failed.SubtaskId) && receipt.ChargedUsd == FrozenPrice.Usd(left.Debit + right.Debit));
        Console.WriteLine("PASS provisional stages, immutable PC on retry, stale worker rejected, exact debit and single settlement.");

        await PersonalLanguageAsync(mixed: true);
        var local = await ConnectAsync(db, "mixed-private", Requester, Hardware() with { PersonalOnly = true });
        var mixed = Jobs(2);
        await RunAdmission.SaveAsync(db, mixed, price, new RunContext { Target = RunTarget.Mixed }, _ct);
        db.ChangeTracker.Clear();
        Require(mixed.Mixed && !mixed.Personal && mixed.EstimatedCost == price.Maximum);
        var before = await TestQueries.Balance(db, Requester, _ct);
        var own = await AcceptAsync(service, mixed.Subtasks.First(), local);
        var remote = await AcceptAsync(service, mixed.Subtasks.Last(), second);
        Advance(10);
        Require(!Present(await service.CompleteSubtaskAsync(own, Result(own), _ct)).TaskCompleted);
        Require(Present(await service.CompleteSubtaskAsync(remote, Result(remote), _ct)).TaskCompleted);
        Require(await TestQueries.State(db, own.SubtaskId, _ct) is { Debits: 0, Earnings: 0 });
        var paid = await TestQueries.State(db, remote.SubtaskId, _ct);
        Require(paid.Debit == left.Debit && paid.Credit == left.Credit &&
            await TestQueries.Balance(db, Requester, _ct) == before - paid.Debit);
        var summary = Present(await evidence.ReceiptAsync(Requester, mixed.Id, _ct));
        Require(summary.Lines.Single(l => l.OwnDevice) is { ChargedUsd: "0", ProviderUsd: "0" } ownLine &&
            ownLine.SubtaskId == own.SubtaskId);
        Require(summary.Lines.Count == 2 && summary.ChargedUsd == FrozenPrice.Usd(paid.Debit));
        Console.WriteLine("PASS mixed settlement, private PC free and network share unchanged.");

        var cohort = Language();
        await RunAdmission.SaveAsync(db, cohort, card.Tokens(3000, 500, GiB), new RunContext(), _ct);
        db.ChangeTracker.Clear();
        var candidates = new List<Guid>();
        foreach (var size in new[] { 4, 8, 16 })
            candidates.Add((await ConnectAsync(db, $"rank-{size}", hardware: Hardware(available: size * GiB, language: true))).Id);
        var group = await service.ReserveBatchAsync(candidates.ToArray(), _ct);
        Require(group.Count == 3);
        var lost = Lease(group[1]);
        Require(Present(await service.FailSubtaskAsync(lost, _ct)).WasReassigned);
        var failedGroup = Present(await evidence.TopologyAsync(Requester, cohort.Id, _ct));
        Require(failedGroup.Nodes.Count == 4 &&
            failedGroup.Nodes.Single(n => n.Incident == ExecutionIncident.Error).SubtaskId == lost.SubtaskId &&
            failedGroup.Nodes.Count(n => n.Attempt == 2 && n.Pc == null && n.Incident == null) == 1);
        var survivors = group.Select(Lease).Where(l => l != lost).ToArray();
        Require(survivors.All(l => failedGroup.Nodes.Any(n => n.SubtaskId == l.SubtaskId &&
            n.Incident == null && n.Attempt == 1)));
        var spare = await ConnectAsync(db, "rank-spare", hardware: Hardware(available: 16 * GiB, language: true));
        var resumed = await service.ReserveBatchAsync([.. candidates, spare.Id], _ct);
        Require(resumed.Count == 3 && survivors.All(l => resumed.Any(r =>
            r.Subtask.Id == l.SubtaskId && Lease(r).DeviceId == l.DeviceId)));
        Require(resumed.Single(r => Lease(r).DeviceId == spare.Id).Subtask.Id ==
            failedGroup.Nodes.Single(n => n.Attempt == 2).SubtaskId);
        Require(await service.FailSubtaskAsync(lost, _ct) == null);
        Require(await service.CancelTaskAsync(cohort.Id, Requester, _ct));

        var large = Jobs(1024);
        db.Tasks.Add(large);
        await SaveAsync(db);
        database.Sql.Reset();
        var batch = Present(await evidence.TopologyAsync(Requester, large.Id, _ct));
        Require(batch.Nodes.Count == 1024 && database.Sql.Statements.Length == commands && batch.Devices == 0);
        await CheckpointLeaseAsync(db, first, second);
        Console.WriteLine($"PASS isolated cooperative failure and replacement on spare PC, owner/key isolation, topology 3/1024 = {commands} SQL commands each.");
        await DecoderEvidenceAsync(db, evidence);
    }

    private static void CheckCapturedMemory(RateCard card)
    {
        const long capacity = 4 * GiB;
        static Meter Capture(string engine, long ram, long video, bool shared) =>
            Meter.Capture(new ExecutionMetricsDto
            {
                DurationSeconds = 5, ComputeSeconds = 1.2, WorkingBytes = ram, AcceleratorBytes = video,
                SharedMemory = shared, InputUnits = 999, OutputUnits = 999
            }, engine, capacity, capacity, false, "inference", 1);
        static Line Charge(FrozenPrice quote, Meter meter) =>
            UsefulWork.Settle(quote, [new Contribution(Guid.NewGuid(), meter)])[0];

        foreach (var phase in new[] { "inference", "training", "training-aggregate", "pipeline-stage", "language" })
        {
            foreach (long ticks in new long[] { 1, 9, 10, 10_800_000, 10_800_001, 6_047_999_999_999 })
            {
                double seconds = TimeSpan.FromTicks(ticks).TotalSeconds;
                var meter = Meter.Capture(new ExecutionMetricsDto
                {
                    ComputeSeconds = seconds, DurationSeconds = seconds, WorkingBytes = GiB
                }, "cpu", capacity, 0, phase == "language", phase, 1);
                Require(meter.ActiveSeconds == ticks / (decimal)TimeSpan.TicksPerSecond);
            }
        }
        Require(Meter.Capture(new ExecutionMetricsDto
        {
            DurationSeconds = 1.08, ComputeSeconds = double.BitIncrement(1.08), WorkingBytes = GiB
        }, "cpu", capacity, 0, false, "training", 1).ActiveSeconds == 0);

        var falseSharing = Capture("cpu", GiB, 3 * GiB, true);
        Require(falseSharing is { Shared: false, VideoBytes: 0, Input: 0, Output: 0 });
        Require(Charge(card.Compute(1, capacity, 0, false, false), falseSharing)
            is { RamFraction: .25m, VideoFraction: 0m, Factor: .85m });
        var discrete = Capture("gpu", GiB, 3 * GiB, true);
        Require(!discrete.Shared && Charge(card.Compute(1, capacity, capacity, true, false), discrete)
            is { RamFraction: .25m, VideoFraction: .75m, Factor: .875m });
        Require(Capture("gpu", capacity + 1, capacity + 1, false)
            is { RamBytes: 0, VideoBytes: 0, ActiveSeconds: 0 });
        var mismatched = Meter.Capture(new ExecutionMetricsDto
        {
            Device = "cpu", ComputeSeconds = 1, DurationSeconds = 3, WorkingBytes = 2 * GiB, MemoryGBytes = 1
        }, "cpu", capacity, 0, false, "inference", 1);
        Require(Charge(card.Compute(1, capacity, 0, false, false), mismatched)
            is { ProviderShare: .80m, Factor: .8m, RamFraction: 0 });

        var unified = card.Compute(1, capacity, capacity, false, true);
        Require(unified.Profile == "unified");
        foreach (var npu in new[] { Capture("npu", GiB, 3 * GiB, false), Capture("npu", 3 * GiB, GiB, true),
                                  Capture("npu", 3 * GiB, 3 * GiB, false), Capture("npu", 3 * GiB, 0, false) })
        {
            Require(npu.Shared && Charge(unified, npu) is
                { RamFraction: .75m, VideoFraction: 0m, Factor: .9375m, Debit: .0001640625m, Credit: .000139453125m });
        }
        // A stored CPU meter with a stale sharing flag cannot turn video bytes into unified RAM.
        Require(Charge(unified, discrete with { Engine = "cpu", Shared = true }) is { RamFraction: .25m, Factor: .8125m });
    }

    private static void CheckDecoderMultipliers()
    {
        // Language stages run on the CPU and report accelerator bytes only for actual DirectX work.
        // Only the leader reports the shared sequence's tokens.
        static Contribution Stage(bool accelerated, bool leader) => new(Guid.NewGuid(),
            Meter.Capture(new ExecutionMetricsDto
            {
                DurationSeconds = 12, ComputeSeconds = 10, WorkingBytes = 4 * GiB,
                AcceleratorBytes = accelerated ? 4 * GiB : 0, SharedMemory = true,
                InputUnits = leader ? 2000 : 0, OutputUnits = leader ? 400 : 0
            }, "cpu", 4 * GiB, 4 * GiB, true, "language-stage", 8));

        var cpu = Stage(false, true);
        var accelerated = Stage(true, false);
        Require(!accelerated.Meter.Shared && accelerated.Meter.VideoBytes == 4 * GiB);
        var standard = new RateCard().Tokens(2000, 400, 8 * GiB);
        Require(standard is { Profile: "decoder-hybrid", VideoBytes: 8 * GiB, Maximum: .0001872m });
        var mixed = UsefulWork.Settle(standard, [cpu, accelerated]);
        Require(mixed.All(l => l is { Weight: .5m, NormalizedSeconds: 10m, RamFraction: 1m, ProviderShare: .85m }));
        Require(mixed[0] is { VideoFraction: 0m, Factor: .65m, Debit: .00006084m, Credit: .000051714m });
        Require(mixed[1] is { VideoFraction: 1m, Factor: 1m, Debit: .0000936m, Credit: .00007956m });

        foreach (var cpuCostsMore in new[] { true, false })
        {
            var rates = new RateCard
            {
                CpuMultiplier = cpuCostsMore ? 2m : .5m, GpuMultiplier = cpuCostsMore ? .5m : 2m,
                RamMultiplier = 1.5m, VideoMemoryMultiplier = 1.2m
            };
            var frozen = rates.Tokens(2000, 400, 8 * GiB).Freeze();
            Require(rates.Tokens(2000, 400, 8 * GiB, cpuOnly: true).Maximum ==
                (cpuCostsMore ? .00035568m : .00013104m));
            rates.CpuMultiplier = rates.GpuMultiplier = 9m;
            var quote = FrozenPrice.Restore(frozen);
            Require(quote.Maximum == (cpuCostsMore ? .000234m : .000312624m));
            var lines = UsefulWork.Settle(quote, [cpu, accelerated]);
            Require(lines[0].Factor == (cpuCostsMore ? 1.25m : .425m));
            Require(lines[1].Factor == (cpuCostsMore ? .845m : 1.67m));
            Require(lines.Sum(l => l.Debit) == .000196092m && lines.Sum(l => l.Debit) < quote.Maximum);
            var full = UsefulWork.Settle(quote, [Stage(!cpuCostsMore, true), Stage(!cpuCostsMore, false)]);
            Require(full.Sum(l => l.Debit) == quote.Maximum);
        }
    }

    private static void CheckTrainingMemory(RateCard card)
    {
        // Two workers process 2 and 3 examples for four epochs, then reuse their memory for one more.
        static Contribution Round(int examples, int epochs) => new(Guid.NewGuid(),
            new Meter("cpu", 1m, 2 * GiB, 0, false, Effort: examples * epochs / 20m, Phase: "training"));
        static Contribution Reduce() => new(Guid.NewGuid(), new Meter("cpu", 1m, 4 * GiB, 0, false,
            Phase: "training-aggregate"));
        var price = card.Compute(5, 8 * GiB, 0, false, false, training: true);
        var lines = UsefulWork.Settle(price, [Round(2, 4), Round(3, 4), Reduce(), Round(2, 1), Round(3, 1), Reduce()]);
        Require(lines.Select(l => l.Weight).SequenceEqual([.288m, .432m, .05m, .072m, .108m, .05m]));
        Require(lines.Where(l => l.Phase == "training").All(l => l is { RamFraction: .25m, Factor: .85m }));
        Require(lines.Where(l => l.Phase == "training-aggregate").All(l => l is { RamFraction: .5m, Factor: .9m }));
        Require(lines[0].Debit == 4m * lines[3].Debit && lines[1].Debit == 4m * lines[4].Debit);
        Require(lines.Sum(l => l.Debit) == .00035803125m && price.Maximum == .00041875m);
        Console.WriteLine("PASS CPU, DirectX and NPU memory, frozen hybrid ceilings and per-round training costs.");
    }

    private static readonly Func<AppDbContext, Guid, Guid, Guid, CancellationToken, Task<bool>> HasPriorDevice =
        EF.CompileAsyncQuery((AppDbContext d, Guid old, Guid device, Guid next, CancellationToken ct) =>
            d.Subtasks.IgnoreQueryFilters().Any(s => s.Id == old && s.DeviceId == device && s.ReplacedById == next &&
                s.Status == SubtaskStatus.Failed && !s.Earnings.Any() && !s.Withdrawals.Any()));
}
