using System.Globalization;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private const int LoRaLimit = 8, LoRaEpochs = 2;

    internal async Task TrainingQuotesAsync()
    {
        await SeedApiAsync();
        var limits = CompletionLimits();
        limits.TrainingConcurrency = 1;
        limits.MaxAdapterRank = 8;
        limits.MaxDatasetMiB = 1;
        // Use the ordinary local broker and its in-memory model metadata handler.
        // The inline training examples require neither a dataset download nor a real Hub connection.
        await using var app = await HostAsync(limits, completions: true);
        using var cache = new QuoteCache(Options.Create(new QuoteSettings()));
        try
        {
            var partial = await LoRaTrainingAsync(app, limits, cache, 4, quoted: true);
            var full = await LoRaTrainingAsync(app, limits, cache, LoRaLimit, quoted: true);
            var legacy = await LoRaTrainingAsync(app, limits, cache, 4, quoted: false);
            // Same model, two PCs and memory counters. Only the validated number of updates changes.
            const decimal scale = .000000000001m;
            Require(partial < full && Math.Abs(2m * partial - full) <= scale);
            Require(legacy < partial && Math.Abs(2m * legacy - partial) <= scale);
            Console.WriteLine("PASS LoRA charges 4 or 8 accepted optimizer steps once across two PCs, legacy still uses 2 epochs.");
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    private async Task<decimal> LoRaTrainingAsync(WebApplication app, LanguageOptions limits, QuoteCache cache,
        int actual, bool quoted)
    {
        var rates = Options.Create(new RateCard());
        var settings = Options.Create(limits);
        var id = Guid.NewGuid();
        TrainingPrices Prices(RunContext context) => new(new Quotes(cache, database.Clock, context, rates),
            rates, settings, Options.Create(new InferenceOptions()), context);
        QuoteDto Issue(string owner = ApiOwner, string source = "language") =>
            Prices(new RunContext()).Issue(owner, new TrainingQuoteRequest(id, source, LoRaLimit));
        var quote = quoted ? Issue() : null;
        var request = new LanguageTaskRequest
        {
            TaskId = id, Type = TaskType.Train, Model = Model, Revision = CompletionModel.All.Single(m => m.Id == Model).Revision,
            Prompt = "local training example", Epochs = LoRaEpochs, WorkerCount = 2, AdapterRank = 4, LearningRate = .01,
            ContextTokens = 64, Precision = "float32", SequencesPerStep = 1,
            MaxTrainingSteps = quoted ? LoRaLimit : null, QuoteId = quote?.QuoteId,
            MaxCostUsd = quoted ? decimal.Parse(Present(quote).MaximumUsd, CultureInfo.InvariantCulture) : null
        };
        async Task<TaskDto> SubmitAsync(LanguageTaskRequest input)
        {
            await using var db = database.Open();
            var context = new RunContext();
            var store = new LanguageStore(db, database.Clock, rates, context, Prices(context));
            var handler = new LanguageTaskHandler(db, store, app.Services.GetRequiredService<ModelCatalog>(),
                app.Services.GetRequiredService<DispatchWakeup>(), app.Services.GetRequiredService<TaskArtifactStorage>(),
                app.Services.GetRequiredService<RecentRoutes>(), settings, NullLogger<LanguageTaskHandler>.Instance);
            return await handler.CreateAsync(input, ApiOwner, _ct);
        }

        async Task RejectAsync(LanguageTaskRequest invalid, int expected)
        {
            try { await SubmitAsync(invalid); }
            catch (AdmissionException error) when (error.Status == expected) { return; }
            throw new InvalidOperationException("An incompatible LoRA quote was accepted.");
        }

        if (quoted)
        {
            await RejectAsync(request with { MaxCostUsd = request.MaxCostUsd - .000000000001m }, 402);
            await RejectAsync(request with { QuoteId = Issue("other-owner").QuoteId }, 409);
            await RejectAsync(request with { QuoteId = Issue(source: "onnx").QuoteId }, 409);
            await RejectAsync(request with { MaxTrainingSteps = LoRaLimit - 1 }, 409);
            await ThrowsAsync<ArgumentException>(() => SubmitAsync(request with { MaxTrainingSteps = 1 }));
            await ThrowsAsync<ArgumentException>(() => SubmitAsync(request with { QuoteId = null }));
            await using var check = database.Open();
            Require(await CompletionReceipt(check, id, _ct) == null);
        }
        Require((await SubmitAsync(request)).Id == id);
        if (quoted)
        {
            Require((await SubmitAsync(request with { QuoteId = Issue().QuoteId })).Id == id);
            await ThrowsAsync<LanguageReplayConflict>(() => SubmitAsync(request with { MaxTrainingSteps = LoRaLimit - 1 }));
            await ThrowsAsync<LanguageReplayConflict>(() => SubmitAsync(request with { MaxCostUsd = request.MaxCostUsd + 1m }));
        }
        var group = await AssignAsync(app, 2);
        var job = group.Job;
        Require(job.TaskId == id && job.Epochs == LoRaEpochs && job.Layers.Length == 2 &&
            job.MaxTrainingSteps == (quoted ? LoRaLimit : limits.MaxTrainingSteps));
        job.ValidatePurpose();
        Require(job.Workload.TrainingOnly && job.Workload.EvaluationSlots == 0 &&
            job.Workload.AttentionPageTokens == 0);
        await using var db = database.Open();
        var holds = Present(await CompletionReceipt(db, id, _ct));
        Require(holds is { Charged: null, Priced: true, Reserved: > 0 } &&
            (!quoted || holds.Reserved == request.MaxCostUsd));
        var evidence = new TaskEvidence(db, new RunContext());
        var pending = Present(await evidence.ReceiptAsync(ApiOwner, id, _ct));
        Require(pending.MaxTrainingSteps == request.MaxTrainingSteps && pending.BilledTrainingSteps == null);
        var store = new LanguageStore(db, database.Clock);
        var lease = group.Leases[0];
        var permission = await store.AuthorizeAsync(new(lease.SubtaskId, lease.LeaseId), lease.ProviderId, _ct);
        database.Sql.Reset();
        var (members, _) = await store.ActiveAsync(permission, limits, _ct);
        Require(members.Length == 2 && database.Sql.Statements.Length == 1);
        var ready = members.Select((member, index) =>
        {
            var layout = WeightLayout.ForStage(job.Model.Config.Shape, member.Assignment.Definition.Layers,
                job.Workload.ReturnToEmbedding).ToArray();
            return new WorkerReady(layout.Sum(w => w.Elements * 4L), 0, layout.Length, 8L << 20, index + 1,
                InitialVersion: 0, TotalSteps: index == 0 ? actual : 0);
        }).ToArray();
        for (int i = 0; i < members.Length; i++) RunReports.CheckReady(members[i], ready[i]);
        RejectReceipt(() => RunReports.CheckReady(members[0], ready[0] with { AssignedBytes = ready[0].AssignedBytes - 1 }));
        RejectReceipt(() => RunReports.CheckReady(members[1], ready[1] with { AssignedBytes = ready[1].AssignedBytes + 1 }));
        RejectReceipt(() => RunReports.CheckReady(members[0], ready[0] with { Tensors = ready[0].Tensors + 1 }));
        RejectReceipt(() => RunReports.CheckReady(members[0], ready[0] with { TotalSteps = LoRaEpochs - 1 }));
        RejectReceipt(() => RunReports.CheckReady(members[0], ready[0] with { TotalSteps = job.MaxTrainingSteps + 1 }));
        var (leader, peer, traffic) = LoRaReports(job, actual);
        var files = actual == LoRaLimit ? AdapterFiles(job, ref leader, ref peer) : null;
        var reports = new[] { leader, peer };
        for (int i = 0; i < members.Length; i++) RunReports.Check(members[i], ready[i], reports[i], actual, 1);
        RejectReceipt(() => RunReports.Check(members[0], ready[0], leader with { Version = actual + 1 }, actual, 1));
        RejectReceipt(() => RunReports.Check(members[0], ready[0], leader with { Loss = double.NaN }, actual, 1));
        RejectReceipt(() => RunReports.Check(members[1], ready[1], peer with { AdapterBytes = 0 }, actual, 1));
        RejectReceipt(() => RunReports.Check(members[1], ready[1], peer with { AdapterBytes = peer.AdapterBytes + 1 }, actual, 1));
        RejectReceipt(() => RunReports.Check(members[0], ready[0], leader with { AdapterLayerHashes = [0] }, actual, 1));
        RejectReceipt(() => ExecutionRoom.ValidateGroup(job, actual, actual - 1, reports, [traffic]));
        RejectReceipt(() => ExecutionRoom.ValidateGroup(job, actual, actual,
            [leader, peer with { Version = actual - 1 }], [traffic]));
        ExecutionRoom.ValidateGroup(job, actual, actual, reports, [traffic]);

        // The broker converts execution reports, never a count supplied to an API by a provider.
        var now = database.Clock.GetUtcNow().UtcDateTime;
        var participants = members.Select((member, i) => (member.Lease,
            Result: RunReports.Create(member, ready[i], reports[i], now))).ToArray();
        Require(participants[0].Result.Metrics.InputUnits == actual && participants[1].Result.Metrics.InputUnits == 0);
        var dispatcher = database.Service(db);
        Require(!await dispatcher.CompleteGroupAsync(participants[..1], _ct));
        Require(await StateAsync(group) is { Charges: 0, Earnings: 0, Completed: 0 });
        Require(await dispatcher.CompleteGroupAsync(participants, _ct));
        Require(await dispatcher.CompleteGroupAsync(participants, _ct));
        Require(await StateAsync(group) == new State(TaskState.Completed, 2, 0, 0, 2, 2));
        database.Sql.Reset();
        var receipt = Present(await evidence.ReceiptAsync(ApiOwner, id, _ct));
        Require(database.Sql.Statements.Length == 2);
        var charge = decimal.Parse(receipt.ChargedUsd, CultureInfo.InvariantCulture);
        Require(receipt.Lines.Count == 2 && receipt.Lines.Sum(l => l.InputUnits) == actual &&
            receipt.Lines.Single(l => l.SubtaskId == lease.SubtaskId).InputUnits == actual);
        Require(receipt.MaxTrainingSteps == request.MaxTrainingSteps && receipt.BilledTrainingSteps == (quoted ? actual : null));
        Require(receipt.ReservedUsd == "0" && charge > 0 && charge <= holds.Reserved &&
            (!quoted || actual == LoRaLimit || charge < holds.Reserved));
        Require(receipt.Lines.Sum(l => l.NormalizedSeconds) ==
            rates.Value.TrainingSecondsPerStep * (quoted ? actual : LoRaEpochs));
        if (quoted) Require((await SubmitAsync(request)).Id == id);
        Require(Present(await CompletionReceipt(db, id, _ct)).Charged == charge);
        if (files != null) await VerifyAdapterExportAsync(store, group, members, files);
        Console.WriteLine(FormattableString.Invariant(
            $"PASS quoted={quoted}, actual steps={actual}, charged={charge}, ceiling={holds.Reserved}, 1 SQL cohort, 2 SQL receipt."));
        return charge;
    }

    private static (WorkerResult Leader, WorkerResult Peer, PeerLink.Traffic Link) LoRaReports(ClusterJob job, int steps)
    {
        // Each update sends one packed training frame plus its gradient, prepare and commit.
        Require(!job.Workload.ReturnToEmbedding && job.SequencesPerStep == 1);
        int calls = 4 * steps, positions = 3 * steps;
        int width = job.Workload.WeightBytes * job.Model.Config.HiddenSize;
        long sent = (PeerLink.RequestBytes + PeerLink.SocketHeader) * calls + positions * (width + sizeof(int));
        long received = (PeerLink.ReplyBytes + PeerLink.SocketHeader) * calls + positions * width;
        var traffic = new PeerLink.Traffic(false, calls, sent + PeerLink.SocketHeader, received);
        long Size(int index) => new AdapterCheckpoint(new(job.Model.Config, job.Workload, job.Layers[index])).Length;
        var leader = new WorkerResult(0, steps, TimeSpan.FromMilliseconds(200).Ticks, calls, sent, received,
            positions, null, 2d, 1d, new string('a', 64), Size(0), 0);
        var peer = leader with
        {
            Index = 1, SentBytes = received, ReceivedBytes = sent + PeerLink.SocketHeader,
            InitialLoss = null, Loss = null, AdapterSha256 = new string('b', 64), AdapterBytes = Size(1)
        };
        return (leader, peer, traffic);
    }

    private static void RejectReceipt(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("An inconsistent broker report was accepted.");
    }
}
