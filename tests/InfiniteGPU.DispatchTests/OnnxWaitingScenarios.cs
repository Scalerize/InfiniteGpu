using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed class NoOnnxCatalog : IModelCatalogReader
    {
        public Task<PipelineBundle> ReadAsync(string model, string? revision, CancellationToken ct) =>
            throw new InvalidOperationException("The scheduler must not open an ONNX graph.");
    }

    private sealed record WaitingItem(Guid Id, Guid? Batch, string Spec, long Ram, string? Price);
    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<WaitingItem>> WaitingItems =
        EF.CompileAsyncQuery((AppDbContext db, Guid id) =>
            db.Subtasks.AsNoTracking().Where(s => s.TaskId == id).OrderBy(s => s.ShardIndex)
                .Select(s => new WaitingItem(s.Id, s.BatchGroupId, s.ExecutionSpecJson, s.RequiredRamBytes, s.Task.PricingJson)));

    private async Task WaitingOnnxAsync(AppDbContext db, WorkerConnection worker, InferenceOptions limits)
    {
        foreach (bool enabled in new[] { false, true })
        {
            var legacy = TemplateStore.ConvertLegacy(Jobs(), null, partitioning: new() { Enabled = enabled });
            var saved = TemplateStore.ReadDefinition(legacy.Versions.Single().DefinitionJson, 1, true);
            Require(saved.Partitioning?.Enabled == enabled && saved.MaxItems == (enabled ? 1 : 1024));
        }

        Entity.Task Queued(int count, RunTarget target)
        {
            var task = Jobs(count, ram: 12 * GiB);
            task.RequiredDiskBytes = 2 * GiB;
            task.Personal = target == RunTarget.Personal;
            task.Mixed = target == RunTarget.Mixed;
            var price = new RateCard().Compute(count, task.RequiredRamBytes * count, 0, false, false);
            task.PricingJson = price.Freeze();
            task.ReferenceHourly = task.Personal ? 0 : price.ConservativeHourly;
            string spec = Present(OnnxCompilerAdmission.DeferredSpec(task, null, 1024, count, limits));
            Require(OnnxCompilerAdmission.DeferredSpec(task, new() { Enabled = false }, 0, count, limits) == null);
            Require(OnnxCompilerAdmission.DeferredSpec(task, new() { Enabled = true }, 0, count, limits) == null);
            foreach (var item in task.Subtasks) item.ExecutionSpecJson = spec;
            db.Tasks.Add(task);
            return task;
        }

        Task<bool> Replan(Entity.Task task) => OnnxCompilerAdmission.TryReplanAsync(db, task.Id,
            task.Subtasks.First().ExecutionSpecJson, Now, _limits, limits, _ct);

        var untouched = Queued(2, RunTarget.Network);
        db.ExecutionLeases.Add(new Entity.ExecutionLease
        {
            Id = Guid.NewGuid(), SubtaskId = untouched.Subtasks.Last().Id, DeviceId = worker.Id,
            ProviderUserId = worker.ProviderId, AcquiredAtUtc = Now.AddMinutes(-2),
            ExpiresAtUtc = Now.AddMinutes(-1), ReleasedAtUtc = Now.AddMinutes(-1)
        });
        var retry = Queued(2, RunTarget.Mixed);
        retry.Subtasks.Last().PriorAttempts = 1;
        await SaveAsync(db);
        foreach (var task in new[] { untouched, retry })
        {
            var initial = await WaitingItems(db, task.Id).ToArrayAsync(_ct);
            Require(!await Replan(task));
            var unchanged = await WaitingItems(db, task.Id).ToArrayAsync(_ct);
            Require(initial.SequenceEqual(unchanged));
        }

        foreach (var mode in new[] { RunTarget.Personal, RunTarget.Mixed, RunTarget.Network })
        {
            int examples = mode == RunTarget.Network ? 1024 : 1;
            var task = Queued(examples, mode);
            await SaveAsync(db);
            if (mode == RunTarget.Network)
            {
                var full = await ConnectAsync(db, "full-then-gone", Other, Hardware(protocol: 3));
                LiveWorkers.Register(full);
                try { Require(!await Replan(task)); }
                finally { LiveWorkers.Remove(full); }
            }
            database.Sql.Reset();
            database.Sql.CaptureSelectTag = "Dispatch.PendingOnnx";
            Require(await Replan(task));
            var sql = database.Sql.Statements;
            Require(sql.Length == 4 && sql[0].StartsWith("-- Dispatch.PendingOnnx") && !sql[0].Contains("[Params]") &&
                sql[1].StartsWith("-- Dispatch.Offers") && sql[2].Contains("sp_getapplock") && sql[3].Contains("UPDATE s"));
            await database.Sql.InspectPlanAsync($"Queued ONNX ({examples} item(s))", db, _ct);
            var converted = await WaitingItems(db, task.Id).ToArrayAsync(_ct);
            long expected = (long)((mode == RunTarget.Network ? 2 : 8) * GiB * task.ResourceSafetyFactor);
            Require(converted.Length == examples && converted.All(s => s.Ram == expected && s.Batch == null &&
                s.Price == task.PricingJson && s.Spec.StartsWith(OnnxCompilerAdmission.SpecPrefix, StringComparison.Ordinal)));
            Require(!await Replan(task));
            Console.WriteLine($"PASS queued ONNX {mode}, {examples} item(s), 2 reads, 1 grant lock and 1 guarded update, stable price.");
        }
        Console.WriteLine("PASS ONNX direct placement preserved until disconnect, old leases and previous attempts fence the entire batch.");
    }
}
