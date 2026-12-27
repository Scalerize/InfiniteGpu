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
        var old = Hardware(language: true, protocol: 4);
        var current = Hardware(language: true, protocol: 5);
        var legacy = await ConnectAsync(db, "archive-v4", Other, old);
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
        var offers = new[] { legacy, reader }.Select(pc =>
            new WorkerProfile(pc.Id, 8 * GiB, 8 * GiB, GiB, GiB, 10, 100, 1, null, true)
                { SupportsTensorTraining = pc.Id == reader.Id }.ToOffer("", config.NumHiddenLayers)).ToArray();
        foreach (bool training in new[] { false, true })
        foreach (bool wide in new[] { false, true })
        foreach (bool historical in new[] { false, true })
        {
            var file = new PipelineFile("pytorch_model.bin", "pytorch_model.bin", wide ? 4 * GiB : uint.MaxValue, null);
            var model = new HubRevision("test/model", new string('b', 40), false, config) { Sources = [file] };
            var work = new Workload(32, 8, AdapterRank: training ? 4 : 0, Frames: 2,
                ReturnToEmbedding: true, SourceWeightBytes: 2) { TrainingOnly = training };
            Require(DecoderPlacement.Online(config.Shape, work, offers, false, model.RequiresZip64Reader) == (wide ? 1 : 2));
            var fit = DecoderPlacement.Fit(model, work, offers[..1], 1, new PlacementOptions(4, 5), false, policy, null, _ct);
            Require((fit.Placement == null) == wide);
            var selected = Present(DecoderPlacement.Fit(model, work, offers, 1,
                new PlacementOptions(4, 5), false, policy, null, _ct).Placement);
            if (wide) Require(selected.Stages.Single().Worker == reader.Id.ToString("N"));
            var parent = Jobs(type: training ? TaskType.Train : TaskType.Inference);
            parent.Subtasks.Clear();
            var stage = LanguageStages.Describe(model, work, selected.Stages, offers).Single();
            var job = new ClusterJob(parent.Id, model, work, [selected.Stages.Single().Layers], training ? 0 : 1,
                training ? 1 : 0, training ? .001 : 0, training ? 10 : 0, 1 << 20);
            var item = LanguageStages.Create(job, stage, null, Now);
            Require(item.ExecutionSpecJson.Contains(LanguageSpec.ReaderKey, StringComparison.Ordinal));
            if (historical)
            {
                var previous = System.Text.Json.Nodes.JsonNode.Parse(item.ExecutionSpecJson)!.AsObject();
                Require(previous.Remove("zip64Reader"));
                item.ExecutionSpecJson = previous.ToJsonString();
            }
            parent.Subtasks.Add(item);
            db.Tasks.Add(parent);
            await SaveAsync(db);
            database.Sql.Reset();
            var first = await service.ReserveBatchAsync([legacy.Id], _ct);
            Require(database.Sql.Statements.Count(s => s.StartsWith("-- Dispatch.LegacyArchives", StringComparison.Ordinal)) ==
                (historical ? 1 : 0));
            Require(first.Count == (wide ? 0 : 1));
            if (!wide)
            {
                Require(await service.UpdateProgressAsync(Lease(first.Single()), 5, _ct) != null);
                Require(await service.CancelTaskAsync(parent.Id, Requester, _ct));
                continue;
            }

            var grant = (await service.ReserveBatchAsync([reader.Id], _ct)).Single();
            var lease = Lease(grant);
            var ticket = new LanguageTicketRequest(item.Id, lease.LeaseId);
            await store.AuthorizeAsync(ticket, Provider, _ct);
            var down = await ConnectAsync(db, "archive-reader", Provider, old);
            Require(down.Id == reader.Id);
            var stale = lease with { ConnectionId = down.ConnectionId };
            Require(await service.UpdateProgressAsync(stale, 20, _ct) == null);
            Require(!await service.CompleteGroupAsync([(stale, Report(grant).Result)], _ct));
            var authorized = await store.AuthorizeAsync(ticket, Provider, _ct);
            // A lease lookup is a narrow read. Both generations must be
            // rejected before an assignment or ticket is available.
            await ThrowsAsync<UnauthorizedAccessException>(() => store.ActiveAsync(authorized, policy, _ct));
            Require(await TestQueries.State(db, item.Id, _ct) is { Earnings: 0, Debits: 0, LiveLeases: 1 });
            reader = await ConnectAsync(db, "archive-reader", Provider, current);
            Require(await service.UpdateProgressAsync(lease with { ConnectionId = reader.ConnectionId }, 30, _ct) != null);
            Require(await service.CancelTaskAsync(parent.Id, Requester, _ct));
        }
        await CheckComponentReconnectAsync(db);
        Console.WriteLine("PASS ZIP64 reader boundary, whole-layer LoRA and inference, old rows, V4 withdrawal and V5 restoration.");
    }

    private async Task CheckComponentReconnectAsync(AppDbContext db)
    {
        var service = database.Service(db);
        var modern = ActivationHardware() with { ProtocolVersion = 5, KernelRuntime = KernelRuntimeDto.Current };
        var pc = await ConnectAsync(db, "component-reconnect", Provider, modern);
        var task = Jobs();
        var stage = task.Subtasks.Single();
        stage.Pipeline = true;
        stage.ExecutionSpecJson = """{"runMode":"pipeline","pipeline":{"runtime":"dotnet-pipelines-v2"}}""";
        db.Tasks.Add(task);
        await SaveAsync(db);
        var lease = await AcceptAsync(service, stage, pc);
        var down = await ConnectAsync(db, "component-reconnect", Provider, modern with { KernelRuntime = null });
        Require(down.Id == pc.Id && down.Capabilities?.ProtocolVersion == 4);
        var stale = lease with { ConnectionId = down.ConnectionId };
        Require(await service.UpdateProgressAsync(stale, 15, _ct) == null);
        Require(await service.FailSubtaskAsync(stale, _ct) == null);
        var restored = await ConnectAsync(db, "component-reconnect", Provider, modern);
        Require(await service.UpdateProgressAsync(lease with { ConnectionId = restored.ConnectionId }, 30, _ct) != null);
        Require(await service.CancelTaskAsync(task.Id, Requester, _ct));
    }
}
