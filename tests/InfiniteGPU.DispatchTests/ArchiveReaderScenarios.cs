using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task CheckArchiveReadersAsync(AppDbContext db)
    {
        var current = Hardware(language: true);
        foreach (int retired in new[] { 4, 5 })
            Require(await database.Registry(db).JoinAsync(Other, "archive-reader", "retired",
                current with { ProtocolVersion = retired }, _ct) == null);
        var reader = await ConnectAsync(db, "archive-reader", Provider, current);
        var store = new LanguageStore(db, database.Clock);
        var service = database.Service(db);
        var policy = new LanguageOptions { MaxWorkers = 4, OfferLimit = 4, FrameMiB = 1, MaxRelayMiB = 8, MaxHourlyRelayMiB = 8 };
        var config = new DecoderConfig
        {
            ModelType = "llama", HiddenSize = 64, IntermediateSize = 96, NumHiddenLayers = 2,
            NumAttentionHeads = 2, NumKeyValueHeads = 1, MaxPositionEmbeddings = 64,
            VocabSize = 128, TieWordEmbeddings = true, TorchDtype = "bfloat16"
        };
        var offers = new[] { reader }.Select(pc =>
            new WorkerProfile(pc.Id, 8 * GiB, 8 * GiB, GiB, GiB, 10, 100, 1, null, true)
                { SupportsTensorTraining = true }.ToOffer("", config.NumHiddenLayers)).ToArray();
        foreach (bool training in new[] { false, true })
        foreach (bool wide in new[] { false, true })
        {
            var file = new PipelineFile("pytorch_model.bin", "pytorch_model.bin", wide ? 4 * GiB : uint.MaxValue, null);
            var model = new HubRevision("test/model", new string('b', 40), false, config) { Sources = [file] };
            var work = new Workload(32, 8, AdapterRank: training ? 4 : 0, Frames: 2,
                ReturnToEmbedding: true, SourceWeightBytes: 2) { TrainingOnly = training };
            Require(DecoderPlacement.Online(config.Shape, work, offers, false) == 1);
            var selected = Present(DecoderPlacement.Fit(model, work, offers, 1,
                new PlacementOptions(4, 5), false, policy, null, _ct).Placement);
            Require(selected.Stages.Single().Worker == reader.Id.ToString("N"));
            var parent = Jobs(type: training ? TaskType.Train : TaskType.Inference);
            parent.Subtasks.Clear();
            var stage = LanguageStages.Describe(model, work, selected.Stages, offers).Single();
            var job = new ClusterJob(parent.Id, model, work, [selected.Stages.Single().Layers], training ? 0 : 1,
                training ? 1 : 0, training ? .001 : 0, training ? 10 : 0, 1 << 20);
            var item = LanguageStages.Create(job, stage, null, Now);
            parent.Subtasks.Add(item);
            db.Tasks.Add(parent);
            await SaveAsync(db);
            var grant = (await service.ReserveBatchAsync([reader.Id], _ct)).Single();
            var lease = Lease(grant);
            var ticket = new LanguageTicketRequest(item.Id, lease.LeaseId);
            var authorized = await store.AuthorizeAsync(ticket, Provider, _ct);
            var down = await ConnectAsync(db, "archive-reader", Provider, Hardware());
            Require(down.Id == reader.Id);
            var stale = lease with { ConnectionId = down.ConnectionId };
            Require(await service.UpdateProgressAsync(stale, 20, _ct) == null);
            Require(!await service.CompleteGroupAsync([(stale, Report(grant).Result)], _ct));
            await ThrowsAsync<UnauthorizedAccessException>(() => store.AuthorizeAsync(ticket, Provider, _ct));
            await ThrowsAsync<UnauthorizedAccessException>(() => store.ActiveAsync(authorized, policy, _ct));
            Require(await TestQueries.State(db, item.Id, _ct) is { Earnings: 0, Debits: 0, LiveLeases: 1 });
            reader = await ConnectAsync(db, "archive-reader", Provider, current);
            await store.AuthorizeAsync(ticket, Provider, _ct);
            Require(await service.UpdateProgressAsync(lease with { ConnectionId = reader.ConnectionId }, 30, _ct) != null);
            Require(await service.CancelTaskAsync(parent.Id, Requester, _ct));
        }
        await CheckComponentReconnectAsync(db);
        Console.WriteLine("PASS ZIP64 reader boundary, whole-layer LoRA and inference, V6 withdrawal and restoration.");
    }

    private async Task CheckComponentReconnectAsync(AppDbContext db)
    {
        var service = database.Service(db);
        var modern = ActivationHardware();
        var pc = await ConnectAsync(db, "component-reconnect", Provider, modern);
        var task = Jobs();
        var stage = task.Subtasks.Single();
        stage.Pipeline = true;
        stage.ExecutionSpecJson = """{"runMode":"pipeline","pipeline":{"runtime":"dotnet-pipelines-v2"}}""";
        db.Tasks.Add(task);
        await SaveAsync(db);
        var lease = await AcceptAsync(service, stage, pc);
        var down = await ConnectAsync(db, "component-reconnect", Provider, Hardware());
        Require(down.Id == pc.Id && down.Capabilities?.SupportsPipelines == false);
        var stale = lease with { ConnectionId = down.ConnectionId };
        Require(await service.UpdateProgressAsync(stale, 15, _ct) == null);
        Require(await service.FailSubtaskAsync(stale, _ct) == null);
        var restored = await ConnectAsync(db, "component-reconnect", Provider, modern);
        Require(await service.UpdateProgressAsync(lease with { ConnectionId = restored.ConnectionId }, 30, _ct) != null);
        Require(await service.CancelTaskAsync(task.Id, Requester, _ct));
    }
}
