using System.Text.Json;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed class DeferredCatalog(PipelineBundle bundle) : IModelCatalogReader
    {
        internal bool Unavailable { get; set; }
        internal Func<Task>? BeforeRefit { get; set; }

        public async Task<PipelineBundle> ReadAsync(string model, string? revision, CancellationToken ct)
        {
            Require(model == bundle.Repository && revision == bundle.Revision);
            if (Unavailable) throw new NotSupportedException();
            if (BeforeRefit != null) await BeforeRefit();
            return bundle;
        }
    }

    private sealed record PipelineRow(Guid Id, int Position, Guid? Stage, Guid? Group, string Parameters, string Spec,
        string? Price, bool Detached);

    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<PipelineRow>> PipelineRows =
        EF.CompileAsyncQuery((AppDbContext db, Guid id) =>
            db.Subtasks.AsNoTracking().Where(s => s.TaskId == id)
                .OrderBy(s => s.ShardIndex)
                .Select(s => new PipelineRow(s.Id, s.ShardIndex, s.ExecutionStageId, s.BatchGroupId, s.Params,
                    s.ExecutionSpecJson, s.Task.PricingJson,
                    s.Task.Items.Any(i => i.Position == s.ShardIndex && i.ResultSubtaskId == null))));

    internal async Task WaitingPipelinesAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        var pc = await ConnectAsync(db, "offline-encoder", hardware: ActivationHardware() with
        {
            AvailableRamBytes = 4 * GiB
        });
        LiveWorkers.Register(pc);
        try
        {
            await CheckWaitingVocoderAsync(db, pc);
            await CheckWaitingPipelineAsync(db, pc);
        }
        finally { LiveWorkers.Remove(pc); }
    }

    private async Task CheckWaitingPipelineAsync(AppDbContext db, WorkerConnection pc)
    {
        const string task = "feature-extraction";
        var model = new PipelineNetwork(PipelineFamily.Encoder, 6, 512, 2048, 8, 4096)
            { TextEncoder = new TextEncoderGeometry(0, false, TextPositionBias.None) };
        var block = new BlockFootprint(10 * GiB / model.Blocks, 10 * GiB / model.Blocks);
        var layout = new PipelineLayout(model, Enumerable.Repeat(block, model.Blocks).ToArray(), default, 1024);
        var bundle = new PipelineBundle("local/fixture", new string('d', 40), task, "bert", "", [])
            { Network = model, Layout = layout, Program = new("bert", [task]) };
        var catalog = new DeferredCatalog(bundle);
        var definition = new TemplateDefinition("huggingface", bundle.Repository,
            [new("text", "text")], [new("features", "json")], bundle.Revision, task);
        var signature = new ModelSignature(definition.Source, bundle.Repository, definition.Inputs, definition.Outputs,
            bundle.Revision, task, 10 * GiB);
        var policy = new PipelineLimits { AllocationMarginPercent = 0, MatrixWorkspaceMiB = 0 };
        var writer = new ModelRunWriter(db, database.Clock, new RunContext(), null!, null!, Options.Create(policy));
        var queue = new WaitingInference(db, database.Clock, catalog,
            new PipelineCapacityReader(db, database.Clock, database.Options), database.Options, Options.Create(new InferenceOptions()));
        async Task<Guid> Enqueue(int count)
        {
            var id = Guid.NewGuid();
            var rows = Enumerable.Range(0, count).Select(i => new Dictionary<string, JsonElement>
                { ["text"] = JsonSerializer.SerializeToElement($"Café \"{i}\" 🚀") }).ToArray();
            var input = new BoundInputs(rows, 0);
            var plan = PipelineSchedule.Create(definition, input, bundle, policy, []);
            Require(plan.Deferred != null);
            await writer.PipelineAsync(Requester, id, "offline", definition, input, signature, plan,
                new RateCard().Compute(count, plan.PeakBytes * count, 0, false, false), _ct);
            db.ChangeTracker.Clear();
            return id;
        }

        int? commands = null;
        foreach (int count in new[] { 1, 128 })
        {
            var id = await Enqueue(count);
            var before = await PipelineRows(db, id).ToArrayAsync(_ct);
            Require(before.Length == count && before.All(r => r.Stage == null && !r.Detached));
            catalog.Unavailable = true;
            Require(await queue.RefitAsync(Guid.Empty, _ct) == (before[0].Id, false));
            catalog.Unavailable = false;
            database.Sql.Reset();
            database.Sql.CaptureSelectTag = "Dispatch.WaitingInference";
            Require(await queue.RefitAsync(Guid.Empty, _ct) == (before[0].Id, true));
            var sql = database.Sql.Statements;
            commands ??= sql.Length;
            Require(commands == sql.Length && sql.Count(q => q.StartsWith("-- Dispatch.WaitingInference")) == 1 &&
                !sql[0].Contains("[Params]") && sql.Count(q => q.StartsWith("-- Dispatch.Offers")) == 1 &&
                sql.Count(q => q.Contains("JSON_MODIFY")) == 1);
            await database.Sql.InspectPlanAsync($"Deferred pipeline ({count} inputs)", db, _ct);
            var after = await PipelineRows(db, id).ToArrayAsync(_ct);
            Require(after.Length == count && after.All(r => r.Stage != null && r.Group != null && r.Detached &&
                r.Group == after[0].Group && r.Price == before[0].Price && r.Id == before[r.Position].Id));
            foreach (var row in after)
            {
                var data = Present(JsonSerializer.Deserialize<PipelineParameters>(row.Parameters, JsonSerializerOptions.Web));
                Require(data.Partition is { Stages.Length: > 1 } && data.Inputs["text"].GetString() == $"Café \"{row.Position}\" 🚀");
            }
            Require(await queue.RefitAsync(Guid.Empty, _ct) == (Guid.Empty, false));
            Console.WriteLine($"PASS offline pipeline {count} inputs, {commands} SQL commands, stable IDs, inputs and price.");
        }

        var large = await ConnectAsync(db, "transient-encoder", hardware: ActivationHardware());
        var batch = await Enqueue(1024);
        LiveWorkers.Register(large);
        try
        {
            var direct = await queue.RefitAsync(Guid.Empty, _ct);
            var rows = await WaitingItems(db, batch).ToArrayAsync(_ct);
            Require(direct.Changed && direct.Next == rows[0].Id && rows.Length == 1024 &&
                rows[0].Spec.StartsWith(WaitingPipelineSpec.Prefix, StringComparison.Ordinal) &&
                rows.All(r => r.Batch == null) && rows.Skip(1).All(r => !r.Spec.Contains("deferredPipeline")));
            Require(await queue.RefitAsync(Guid.Empty, _ct) == (direct.Next, false));
        }
        finally { LiveWorkers.Remove(large); }
        Require((await queue.RefitAsync(Guid.Empty, _ct)).Changed);
        var redistributed = await WaitingItems(db, batch).ToArrayAsync(_ct);
        Require(redistributed.Length == 1024 && redistributed.All(r => r.Batch != null && r.Batch == redistributed[0].Batch));
        Console.WriteLine("PASS 1024 queued inputs, full-size provider lost before the first lease, smaller stages fitted.");

        // A template can have many ordinary shards totalling 10 GiB, as above.
        // Only a pinned, individually wide .bin changes its runtime.
        var archiveId = await Enqueue(2);
        var original = await PipelineRows(db, archiveId).ToArrayAsync(_ct);
        var archived = bundle with
        {
            Files = [new PipelineFile("pytorch_model.bin", "pytorch_model.bin", 10 * GiB, null)]
        };
        var archives = new WaitingInference(db, database.Clock, new DeferredCatalog(archived),
            new PipelineCapacityReader(db, database.Clock, database.Options), database.Options, Options.Create(new InferenceOptions()));
        Require(await archives.RefitAsync(Guid.Empty, _ct) == (original[0].Id, true));
        var promoted = await PipelineRows(db, archiveId).ToArrayAsync(_ct);
        Require(promoted.Length == 2 && promoted.All(r => r.Id == original[r.Position].Id && r.Stage == null &&
            r.Spec.Contains(PipelineSpec.ComponentMarker, StringComparison.Ordinal) && r.Price == original[r.Position].Price &&
            r.Parameters == original[r.Position].Parameters.Replace(PipelineBundle.Runtime, PipelineBundle.ComponentRuntime,
                StringComparison.Ordinal)));
        Require(LiveWorkers.Remove(pc));
        Require(await archives.RefitAsync(Guid.Empty, _ct) == (original[0].Id, false));
        var capable = await ConnectAsync(db, "archive-encoder", hardware: ActivationHardware() with
            { AvailableRamBytes = 4 * GiB });
        LiveWorkers.Register(capable);
        try
        {
            Require(await archives.RefitAsync(Guid.Empty, _ct) == (original[0].Id, true));
            var placed = await PipelineRows(db, archiveId).ToArrayAsync(_ct);
            Require(placed.Length == 2 && placed.All(r => r.Stage != null && r.Price == original[r.Position].Price &&
                r.Spec.Contains(PipelineSpec.ComponentMarker, StringComparison.Ordinal)));
            var excluded = await ConnectAsync(db, "archive-no-pipeline", hardware: Hardware());
            Require(await database.Service(db).AcceptSubtaskAsync(placed[0].Id, excluded.ProviderId, excluded.Id, _ct) == null);
        }
        finally
        {
            LiveWorkers.Remove(capable);
            LiveWorkers.Register(pc);
        }
        Console.WriteLine("PASS pinned ZIP64 queue promotion, V6 refit, preserved inputs, identities and price.");

        var guarded = await Enqueue(2);
        var initial = await PipelineRows(db, guarded).ToArrayAsync(_ct);
        catalog.BeforeRefit = async () =>
        {
            await using var other = database.Open();
            other.ExecutionLeases.Add(new Entity.ExecutionLease
            {
                Id = Guid.NewGuid(), SubtaskId = initial[1].Id, DeviceId = pc.Id, ProviderUserId = pc.ProviderId,
                AcquiredAtUtc = Now.AddMinutes(-2), ExpiresAtUtc = Now.AddMinutes(-1), ReleasedAtUtc = Now.AddMinutes(-1)
            });
            await SaveAsync(other);
        };
        Require(await queue.RefitAsync(Guid.Empty, _ct) == (initial[0].Id, false));
        var unchanged = await PipelineRows(db, guarded).ToArrayAsync(_ct);
        Require(initial.SequenceEqual(unchanged));
        Console.WriteLine("PASS a concurrent lease on a later example fences the entire pipeline.");
    }
}
