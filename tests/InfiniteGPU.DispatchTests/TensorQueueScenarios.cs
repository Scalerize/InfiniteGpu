using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    public async Task TensorQueueAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        int window = _limits.CandidateWindow;
        var service = database.Service(db);
        var model = new HubRevision("synthetic/model", new string('b', 40), false, new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = 1, HiddenSize = 512, IntermediateSize = 1024,
            NumAttentionHeads = 8, NumKeyValueHeads = 4, MaxPositionEmbeddings = 512, VocabSize = 8192,
            TieWordEmbeddings = true
        });
        var work = new Workload(128, 16, 2, Frames: 3, ReturnToEmbedding: true, SourceWeightBytes: 4);
        var fleet = new List<WorkerConnection>();
        var modern = Hardware(language: true) with
            { LanguageMemoryBytes = 2 * GiB };
        var first = await ConnectAsync(db, "rank-a", hardware: modern);
        var second = await ConnectAsync(db, "rank-b", hardware: modern);
        try
        {
            // Never together in a rotating page. Both also sort behind the
            // workers without a language engine in the ordinary memory-ordered offer window.
            for (int i = 0; i < 2 * window; ++i)
            {
                if (i == 0) fleet.Add(first);
                else if (i == window) fleet.Add(second);
                else
                {
                    var idle = new WorkerConnection(Guid.NewGuid(), Provider, $"onnx-{i}", Now)
                        { Capabilities = Hardware() };
                    db.Devices.Add(new Entity.Device
                    {
                        Id = idle.Id, ProviderUserId = Provider, DeviceIdentifier = idle.ConnectionId,
                        LastConnectionId = idle.ConnectionId, IsConnected = true, MaxConcurrentTasks = 1,
                        ProtocolVersion = HardwareCapabilitiesDto.ProfileProtocol, SupportsLanguage = false,
                        HardwareCapabilitiesJson = JsonSerializer.Serialize(idle.Capabilities, JsonSerializerOptions.Web),
                        CapabilitiesMeasuredAtUtc = Now,
                        AvailableRamBytes = 16 * GiB, AvailableDiskBytes = 32 * GiB, ExecutionProvider = "cpu"
                    });
                    fleet.Add(idle);
                }
                LiveWorkers.Register(fleet[^1]);
            }
            await SaveAsync(db);

            var parts = PipelinePlanner.WaitingStages(model.Config.Shape, work, [], 2, 8);
            var job = new ClusterJob(Guid.NewGuid(), model, work, parts.Select(p => p.Layers).ToArray(),
                3, 0, 0, 0, 1 << 20);
            var stages = LanguageStages.Describe(model, work, parts, []);
            var plan = new LanguagePlanDto(model.Repository, model.Commit, true, 0, 128, 0, stages);
            var pending = new DeferredPlacement(9, false, 2);
            var saved = await new LanguageStore(db, database.Clock).InsertAsync(Requester,
                new LanguageTaskRequest { TaskId = job.TaskId, Type = TaskType.Inference,
                    Model = model.Repository, Prompt = "private", WorkerCount = 2 },
                new(plan, job, [null, null], pending), _ct);
            db.ChangeTracker.Clear();
            // Fill the head of the queue with work waiting for the owner's
            // offline PCs. Identical timestamps exercise the SQL GUID tie-break.
            for (int i = 0; i <= window; ++i)
            {
                var previous = new Entity.Task
                {
                    UserId = Requester, Name = "Private job", Type = TaskType.Inference, Personal = true,
                    CreatedAt = Now.AddSeconds(-1), PricingJson = saved.PricingJson
                };
                foreach (var stage in stages)
                    previous.Subtasks.Add(LanguageStages.Create(job with { TaskId = previous.Id }, stage, null,
                        previous.CreatedAt, deferred: pending));
                db.Tasks.Add(previous);
            }
            await SaveAsync(db);
            async Task MeasureCandidatesAsync(Subtask? ordinary)
            {
                database.Sql.Reset();
                database.Sql.CaptureNextSelect = true;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var pairs = await DispatchQueries.Candidates(db, fleet.Take(window).Select(pc => pc.Id).ToArray(),
                    Guid.Empty, "", Now.AddSeconds(-_limits.SweepSeconds), window, window * _limits.BatchSize,
                    _limits.BatchSize, null, false, null).ToArrayAsync(_ct);
                timer.Stop();
                Require(database.Sql.Statements.Length == 1);
                if (ordinary == null) Require(pairs.Length == 0);
                else
                {
                    Require(pairs.All(p => p.Id == ordinary.Id));
                    Require(pairs.Select(p => p.DeviceId).ToHashSet().SetEquals(fleet.Skip(1).Take(window - 1).Select(pc => pc.Id)));
                }
                var label = ordinary == null ? "tensor candidate window" : "mixed candidate window";
                Console.WriteLine($"PASS {label}, {pairs.Length} offers in {timer.ElapsedMilliseconds} ms, one SELECT.");
                await database.Sql.InspectPlanAsync(label, db, _ct);
            }

            // Deferred ranks must not enter the ordinary device window before placement.
            await MeasureCandidatesAsync(null);

            for (int page = 0; page < 2; ++page)
            {
                database.Sql.Reset();
                database.Sql.CaptureSelectTag = "Dispatch.WaitingLanguage";
                var grants = await service.ReserveConnectedAsync(_ct);
                var reads = database.Sql.Statements;
                Require(reads.Count(s => s.StartsWith("-- Dispatch.WaitingLanguage", StringComparison.Ordinal)) == 1 &&
                    reads.Count(s => s.StartsWith("-- Dispatch.Offers", StringComparison.Ordinal)) == 1);
                if (page == 0) Require(grants.Count == 0);
                else
                {
                    Require(grants.Count == 2 && grants.All(g => g.Subtask.TaskId == job.TaskId) &&
                        grants.Select(g => g.Subtask.DeviceId).ToHashSet().SetEquals([first.Id, second.Id]));
                    await database.Sql.InspectPlanAsync("waiting tensor continuation", db, _ct);
                }
            }
            var actual = await PlacedRanks(db, saved.Id).ToArrayAsync(_ct);
            Require(actual.Length == 2 && actual.All(r => r.Live == 1 && r.Price == saved.PricingJson &&
                JsonSerializer.Deserialize<LanguageSpec>(r.Spec, LanguageStore.Json)?.Job.TensorParallel == true));
            // Adding ordinary work must still yield all eligible PCs beside the deferred ranks.
            await MeasureCandidatesAsync(await OneAsync(db));
            Console.WriteLine($"PASS {fleet.Count} PCs, two V6 decoders on opposite pages, {window + 1} older jobs, " +
                "one waiting query and one offer query per pass, two leases.");
        }
        finally
        {
            foreach (var pc in fleet) LiveWorkers.Remove(pc);
        }
    }
}
