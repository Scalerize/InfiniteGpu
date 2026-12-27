using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Features.Training.Domain;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private const string TrainingQuoteRoute = "/api/tasks/training/quote";
    private const string CreateTrainingRoute = "/api/tasks/create";
    private sealed record TrainingPost(Guid TaskId, Guid InitialSubtaskId, string ModelUrl, string OptimizerModelUrl,
        string CheckpointUrl, CreateTaskCommand.TrainingParameters Training, TaskType Type = TaskType.Train);
    private sealed record TrainingCreated(Guid Id, int SubtasksCount, decimal EstimatedCost, bool Personal, bool Mixed);

    // Artifact ownership, upload and size checks have a separate Azurite suite. Here equal RAM
    // budgets let us compare a single PC with a distributed execution of the same dataset.
    private sealed class TrainingResourcesFixture : ITaskResourceEstimator
    {
        public Task<TaskResourceRequirementsDto> EstimateAsync(string ownerId, TaskType taskType,
            IEnumerable<string?> artifactUris, TaskResourceRequirementsDto? requested, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(ownerId == Requester && taskType == TaskType.Train &&
                artifactUris.Count(uri => ArtifactReference.TryParse(uri, out _)) == 5);
            return Task.FromResult(new TaskResourceRequirementsDto
                { WorkloadRamBytes = GiB, RamBytes = GiB, DiskBytes = GiB });
        }
    }

    internal async Task TrainingQuotesAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        Require(await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct) == 5);
        await using var app = await StartHostAsync(new FakeGateway(), true, replace: services =>
        {
            services.RemoveAll<ITaskResourceEstimator>();
            services.AddSingleton<ITaskResourceEstimator, TrainingResourcesFixture>();
        });
        using var http = HostClient(app);
        string owner = Jwt(app, Requester), other = Jwt(app, Other);
        var single = TrainingInput(5, 1, 4, 1, false);
        var distributed = TrainingInput(5, 1, 4, 1, true);
        var personal = TrainingInput(5, 1, 4, 1, true);
        var accumulated = TrainingInput(11, 2, 4, 2, false);
        var legacy = TrainingInput(11, 2, 4, 2, false);
        legacy = legacy with { Training = legacy.Training with { MaxTrainingSteps = null, SampleCount = null } };
        var rates = app.Services.GetRequiredService<IOptions<RateCard>>().Value;
        decimal Reference(int steps) => rates.Compute(steps, GiB, 0, false, false, training: true).Maximum;
        try
        {
            var request = new TrainingQuoteRequest(single.TaskId, "onnx", 2);
            await StatusAsync(null, TrainingQuoteRoute, request, HttpStatusCode.Unauthorized);
            foreach (var invalid in new[] { request with { TaskId = Guid.Empty }, request with { Source = "other" },
                         request with { MaxTrainingSteps = 0 }, request with { MaxTrainingSteps = 10_000_001 },
                         request with { Source = "language", MaxTrainingSteps = 10_000_000 } })
                await StatusAsync(owner, TrainingQuoteRoute, invalid, HttpStatusCode.UnprocessableEntity);

            var approved = await QuoteAsync(owner, request);
            const string mixedCreate = "/api/mixed/tasks/create";
            using var mixedResponse = await HostRequestAsync(http, "/api/mixed/tasks/training/quote", owner, request);
            var mixedQuote = Present(await mixedResponse.Content.ReadFromJsonAsync<QuoteDto>(_ct));
            Require(Price(mixedQuote) == Price(approved));
            await StatusAsync(owner, mixedCreate, Accepted(single, approved), HttpStatusCode.Conflict);
            await StatusAsync(owner, CreateTrainingRoute, Accepted(single, mixedQuote), HttpStatusCode.Conflict);
            var foreign = await QuoteAsync(other, request);
            var differentSource = await QuoteAsync(owner, request with { Source = "language" });
            var differentTask = await QuoteAsync(owner, request with { TaskId = Guid.NewGuid() });
            var differentLimit = await QuoteAsync(owner, request with { MaxTrainingSteps = 3 });
            Require(approved.Units == 2 && Price(approved) == Reference(2));
            single = Accepted(single, approved);
            foreach (var unrelated in new[] { foreign, differentSource, differentTask, differentLimit })
                await RejectAsync(single.Training with { QuoteId = unrelated.QuoteId }, HttpStatusCode.Conflict);
            await RejectAsync(single.Training with { MaxCostUsd = Reference(2) - SmallestUsd }, HttpStatusCode.PaymentRequired);
            await RejectAsync(single.Training with { MaxTrainingSteps = 1 }, HttpStatusCode.BadRequest);
            await RejectAsync(single.Training with { SampleCount = 4 }, HttpStatusCode.BadRequest);
            await RejectAsync(single.Training with { SampleCount = null }, HttpStatusCode.BadRequest);
            await RejectAsync(single.Training with { QuoteId = null }, HttpStatusCode.BadRequest);
            await RejectAsync(single.Training with { MaxCostUsd = null }, HttpStatusCode.BadRequest);
            Require(await new TaskEvidence(db, new RunContext()).ReceiptAsync(Requester, single.TaskId, _ct) == null);
            Require((await FinancialStateAsync(db)).Reserved == 0m);

            var first = await CreateAsync(single);
            var repeated = await CreateAsync(single);
            var refreshed = await CreateAsync(Accepted(single, await QuoteAsync(owner, request)));
            Require(first == repeated && repeated == refreshed && first.SubtasksCount == 1 && first.EstimatedCost == Reference(2));
            await RejectAsync(single.Training with { MaxCostUsd = Reference(2) + SmallestUsd }, HttpStatusCode.Conflict);
            Require((await FinancialStateAsync(db)).Reserved == Reference(2));
            var second = await CreateAsync(Accepted(accumulated,
                await QuoteAsync(owner, new TrainingQuoteRequest(accumulated.TaskId, "onnx", 4))));
            Require(second.EstimatedCost == Reference(4) && second.SubtasksCount == 1);
            var historical = await CreateAsync(legacy);
            Require(historical.EstimatedCost == Reference(2) && historical.EstimatedCost < second.EstimatedCost);
            using var splitResponse = await HostRequestAsync(http, "/api/mixed/tasks/training/quote", owner,
                request with { TaskId = distributed.TaskId });
            distributed = Accepted(distributed, Present(await splitResponse.Content.ReadFromJsonAsync<QuoteDto>(_ct)));
            var split = await CreateAsync(distributed, mixedCreate);
            Require(split.Mixed && !split.Personal);
            await StatusAsync(owner, CreateTrainingRoute, distributed, HttpStatusCode.Conflict);
            Require(split.SubtasksCount == 2 && split.EstimatedCost == first.EstimatedCost);
            Require((await FinancialStateAsync(db)).Reserved == first.EstimatedCost * 3 + second.EstimatedCost);
            var personalRequest = request with { TaskId = personal.TaskId };
            const string privateQuote = "/api/personal/tasks/training/quote";
            const string privateCreate = "/api/personal/tasks/create";
            await StatusAsync(null, privateQuote, personalRequest, HttpStatusCode.Unauthorized);
            using var response = await HostRequestAsync(http, privateQuote, owner, personalRequest);
            Require(response.StatusCode == HttpStatusCode.OK);
            var free = Present(await response.Content.ReadFromJsonAsync<QuoteDto>(_ct));
            Require(free is { Units: 2, Unit: "step", QuoteId.Length: 48 } && Price(free) == 0);
            personal = Accepted(personal, free);
            var paid = await QuoteAsync(owner, personalRequest);
            await StatusAsync(owner, privateCreate, Accepted(personal, paid), HttpStatusCode.BadRequest);
            await StatusAsync(owner, privateCreate, personal with { Training = personal.Training with { QuoteId = paid.QuoteId } },
                HttpStatusCode.Conflict);
            var accepted = await CreateAsync(personal, privateCreate);
            Require(accepted is { Personal: true, EstimatedCost: 0, SubtasksCount: 2 });
            Require(await CreateAsync(personal, privateCreate) == accepted);
            await StatusAsync(owner, CreateTrainingRoute, personal, HttpStatusCode.Conflict);
            Require((await FinancialStateAsync(db)).Reserved == first.EstimatedCost * 3 + second.EstimatedCost);
            Console.WriteLine("PASS authenticated training quotes, owner/task/source/step binding, ceiling and refreshed replay.");
        }
        finally { await app.StopAsync(CancellationToken.None); }

        var service = database.Service(db);
        var evidence = new TaskEvidence(db, new RunContext());
        var prior = Present(await evidence.ReceiptAsync(Requester, legacy.TaskId, _ct));
        Require(prior.MaxTrainingSteps == null && prior.BilledTrainingSteps == null);
        Require(await service.CancelTaskAsync(legacy.TaskId, Requester, _ct));
        var priorWorker = await ConnectAsync(db, "quote-legacy", hardware: Hardware(protocol: HardwareCapabilitiesDto.TensorProtocol));
        var beforeLegacyAttempt = await FinancialStateAsync(db);
        Require(await service.AcceptSubtaskAsync(single.InitialSubtaskId, priorWorker.ProviderId, priorWorker.Id, _ct) == null);
        Require(await FinancialStateAsync(db) == beforeLegacyAttempt);

        var current = Hardware(protocol: HardwareCapabilitiesDto.CaptureProtocol);
        var left = await ConnectAsync(db, "quote-left", hardware: current);
        var right = await ConnectAsync(db, "quote-right", Other, current);
        var before = await FinancialStateAsync(db);
        var singleDebit = await FinishSingleAsync(single);
        var accumulatedDebit = await FinishSingleAsync(accumulated);
        await FinishPartialBatchAsync(db, left, right, distributed);
        var distributedDebit = await VerifyTrainingReceiptAsync(db, distributed, 5);
        var after = await FinancialStateAsync(db);
        Require(singleDebit == distributedDebit && accumulatedDebit > singleDebit);
        Require(after.Reserved == 0m && before.Balance - after.Balance == singleDebit + distributedDebit + accumulatedDebit);
        Console.WriteLine(FormattableString.Invariant(
            $"PASS identical ONNX charge on one or two PCs ({singleDebit} USD), no remaining hold."));

        var ownLeft = await ConnectAsync(db, "own-left", Requester, current with { PersonalOnly = true });
        var ownRight = await ConnectAsync(db, "own-right", Requester, current);
        await FinishPartialBatchAsync(db, ownLeft, ownRight, personal);
        var zero = await SettlementForRun(db, Requester, personal.TaskId, _ct);
        Require(zero is { Charge: 0, Maximum: 0, Debited: 0, Paid: 0, Debits: 0, Credits: 0 });
        var receipt = Present(await evidence.ReceiptAsync(Requester, personal.TaskId, _ct));
        Require(receipt is { Status: TaskState.Completed, MaxTrainingSteps: 2, Lines.Count: 5, ReservedUsd: "0" });
        Console.WriteLine("PASS personal training on two PCs with different sharing states. No debits or credits.");

        async Task<decimal> FinishSingleAsync(TrainingPost input)
        {
            var grant = Present(await service.AcceptSubtaskAsync(input.InitialSubtaskId, left.ProviderId, left.Id, _ct));
            var job = grant.Subtask;
            var spec = Present(JsonSerializer.Deserialize<TrainingExecutionSpec>(job.ExecutionSpecJson, JsonSerializerOptions.Web));
            int samples = input.Training.SampleCount!.Value;
            Require(job.ShardCount == 1 && job.BatchGroupId == null && spec.TrainingRound.ExpectedSamples == samples &&
                spec.TrainingRound.TaskId == input.TaskId && spec.TrainingRound.EpochCount == input.Training.Epochs);
            Require(!job.Params.Contains("quoteId") && !job.Params.Contains("maxCostUsd") &&
                !job.Params.Contains("maxTrainingSteps") && !job.Params.Contains("sampleCount"));
            Advance(10);
            var lease = Lease(grant);
            Func<TrainingCheckpointReportDto, TrainingCheckpointReportDto>[] changes =
            [
                r => r with { TotalSampleCount = samples + 1, SampleCount = samples + 1 },
                r => r with { BatchCount = r.BatchCount + 1 },
                r => r with { OptimizerSteps = r.OptimizerSteps + 1 },
                r => r with { RoundIndex = r.RoundIndex + 1 }
            ];
            foreach (var change in changes)
                Require(await service.CompleteSubtaskAsync(lease, CheckpointResult(grant, samples, alter: change), _ct) == null);
            var pending = Present(await evidence.ReceiptAsync(Requester, input.TaskId, _ct));
            Require(pending.MaxTrainingSteps == input.Training.MaxTrainingSteps && pending.BilledTrainingSteps == null &&
                pending.Lines.Count == 0 && pending.ReservedUsd == pending.MaximumUsd);
            var report = CheckpointResult(grant, samples);
            Require(Present(await service.CompleteSubtaskAsync(lease, report, _ct)).TaskCompleted);
            Require(Present(await service.CompleteSubtaskAsync(lease, report, _ct)).Replay);
            return await VerifyTrainingReceiptAsync(db, input, 1);
        }

        async Task StatusAsync<T>(string? token, string route, T body, HttpStatusCode expected)
        {
            using var response = await HostRequestAsync(http, route, token, body);
            Require(response.StatusCode == expected, $"Training HTTP {(int)response.StatusCode}, expected {(int)expected}.");
        }

        Task RejectAsync(CreateTaskCommand.TrainingParameters invalid, HttpStatusCode expected) =>
            StatusAsync(owner, CreateTrainingRoute, single with { Training = invalid }, expected);

        async Task<TrainingCreated> CreateAsync(TrainingPost input, string route = CreateTrainingRoute)
        {
            using var response = await HostRequestAsync(http, route, owner, input);
            Require(response.StatusCode == HttpStatusCode.Created, $"Training admission HTTP {(int)response.StatusCode}.");
            var task = Present(await response.Content.ReadFromJsonAsync<TrainingCreated>(_ct));
            Require(task.Id == input.TaskId);
            return task;
        }

        async Task<QuoteDto> QuoteAsync(string jwt, TrainingQuoteRequest body)
        {
            using var response = await HostRequestAsync(http, TrainingQuoteRoute, jwt, body);
            Require(response.StatusCode == HttpStatusCode.OK, $"Training quote HTTP {(int)response.StatusCode}.");
            var quote = Present(await response.Content.ReadFromJsonAsync<QuoteDto>(_ct));
            Require(quote is { QuoteId.Length: 48, Unit: "step", Currency: "USD", OutputUnits: 0, TransfersBilled: false } &&
                quote.Units == body.MaxTrainingSteps && quote.ExpiresAtUtc != null && Price(quote) > 0);
            return quote;
        }

        static decimal Price(QuoteDto quote) => decimal.Parse(quote.MaximumUsd, CultureInfo.InvariantCulture);
        static TrainingPost Accepted(TrainingPost input, QuoteDto quote) => input with
        {
            Training = input.Training with { QuoteId = quote.QuoteId, MaxCostUsd = Price(quote) }
        };
    }

    private static TrainingPost TrainingInput(int samples, int epochs, int batch, int accumulation, bool distributed)
    {
        Guid task = Guid.NewGuid(), first = Guid.NewGuid();
        string Address(string name, string extension, TaskUploadFileType type = TaskUploadFileType.Model) =>
            ArtifactReference.Create(task, first, type, name, extension);
        var steps = TrainingShardPlanner.ComputeSteps(samples, epochs, batch, accumulation).OptimizerSteps;
        return new TrainingPost(task, first, Address("model", "onnx"), Address("optimizer", "onnx"),
            Address("checkpoint", "ckpt"), new CreateTaskCommand.TrainingParameters
            {
                Epochs = epochs, SampleCount = samples, MaxTrainingSteps = checked((int)steps),
                BatchSize = batch, GradientAccumulationSteps = accumulation, LearningRate = .01m,
                Inputs = [new("x", InferencePayloadType.Binary, Address("x", "npy", TaskUploadFileType.Input))],
                Outputs = [new("y", InferencePayloadType.Binary, Address("target_y", "npy", TaskUploadFileType.Input))],
                Distributed = distributed ? new DistributedTrainingOptionsDto
                {
                    Enabled = true, WorkerCount = 2, LocalEpochs = 1, AggregationStrategy = TrainingShardPlanner.SynchronousSgd
                } : null
            });
    }

    private async Task FinishPartialBatchAsync(AppDbContext db, WorkerConnection left, WorkerConnection right, TrainingPost input,
        Func<Assignment, Task<SubmitResultDto>>? finalCheckpoint = null)
    {
        var service = database.Service(db);
        WorkerConnection[] workers = [left, right];
        for (int round = 0; round < 2; round++)
        {
            var assigned = new WorkerConnection[2 - round];
            foreach (var worker in workers.Take(assigned.Length))
            {
                var grant = Present(await service.ClaimNextSubtaskAsync(worker.ProviderId, worker.Id, _ct));
                var job = grant.Subtask;
                Require(job.TaskId == input.TaskId && job.ShardCount == assigned.Length && job.ShardIndex >= 0);
                assigned[job.ShardIndex] = worker;
                Advance(10);
                Require(await service.CompleteSubtaskAsync(Lease(grant), CheckpointResult(grant, 5, extraSample: true), _ct) == null);
                Require(!Present(await service.CompleteSubtaskAsync(Lease(grant), CheckpointResult(grant, 5), _ct)).TaskCompleted);
            }
            workers = assigned;
            var merge = Present(await service.ClaimNextSubtaskAsync(workers[0].ProviderId, workers[0].Id, _ct));
            Require(merge.Subtask.TaskId == input.TaskId && merge.Subtask.ShardIndex == -1);
            Advance(10);
            var report = round == 1 && finalCheckpoint != null
                ? await finalCheckpoint(merge) : CheckpointResult(merge, 5);
            var result = Present(await service.CompleteSubtaskAsync(Lease(merge), report, _ct));
            Require(result.TaskCompleted == (round == 1));
        }
    }

    private async Task<decimal> VerifyTrainingReceiptAsync(AppDbContext db, TrainingPost input, int lines)
    {
        var evidence = new TaskEvidence(db, new RunContext());
        database.Sql.Reset();
        var receipt = Present(await evidence.ReceiptAsync(Requester, input.TaskId, _ct));
        Require(database.Sql.Statements.Length == 2);
        int steps = input.Training.MaxTrainingSteps!.Value;
        Require(receipt.Lines.Count == lines && receipt.MaxTrainingSteps == steps && receipt.BilledTrainingSteps == steps);
        Require(receipt.Status == TaskState.Completed && receipt.ReservedUsd == "0" && receipt.Lines.Sum(l => l.Weight) == 1m);
        var state = await SettlementForRun(db, Requester, input.TaskId, _ct);
        Require(state.Charge == state.Debited && state.Charge is > 0 && state.Debited <= state.Maximum &&
            state.Paid <= state.Debited && state.Debits == lines && state.Credits == lines);
        Console.WriteLine($"PASS ONNX training {steps} global steps, receipt rows={lines}, 2 SQL reads and one settlement.");
        return state.Debited;
    }
}
