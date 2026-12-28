using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Studio;
using InfiniteGPU.OnnxClusterTests;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // Let Azurite finish a list or delete call before changing a hold or account status.
    // No production clock, scheduler, or privileged endpoint is involved.
    private sealed class ListingBarrier : HttpPipelinePolicy
    {
        public Func<Task>? AfterList;
        public Func<Task>? AfterDelete;
        public int Deletions;

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            ProcessNext(message, pipeline);

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            await ProcessNextAsync(message, pipeline);
            if (message.Response.Status == 200 && message.Request.Uri.Query.Contains("comp=list", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref AfterList, null) is { } callback)
                await callback();
            if (message.Request.Method == RequestMethod.Delete && message.Response.Status == 202)
            {
                Interlocked.Increment(ref Deletions);
                if (Interlocked.Exchange(ref AfterDelete, null) is { } afterDelete) await afterDelete();
            }
        }
    }

    internal async Task RequesterCleanupAsync(string script)
    {
        await SeedAsync();
        await using var storage = await LocalStorage.StartAsync(script, _ct);
        var barrier = new ListingBarrier();
        var options = new BlobClientOptions();
        options.AddPolicy(barrier, HttpPipelinePosition.PerCall);
        await using var app = await StartHostAsync(new FakeGateway(), true, replace: services =>
        {
            services.RemoveAll<BlobServiceClient>();
            services.AddSingleton(storage.CreateClient(options));
        });
        try
        {
            await using var db = database.Open();
            var files = app.Services.GetRequiredService<TaskArtifactStorage>();
            var worker = await ConnectAsync(db, "preserved");
            var task = Jobs();
            var job = task.Subtasks.Single();
            var model = new ArtifactAddress(task.Id, job.Id, TaskUploadFileType.Model, "model", "onnx");
            task.OnnxModelBlobUri = job.OnnxModelBlobUri = model.ToString();
            job.DeviceId = worker.Id;
            job.AssignedProviderId = Provider;
            job.CostUsd = 0.0026m;
            db.Tasks.Add(task);
            var request = new Entity.ReviewRequest
            {
                Id = Guid.NewGuid(), UserId = Requester, RequestedAtUtc = Now, Kind = Entity.ReviewKind.AccountDeletion
            };
            db.ReviewRequests.Add(request);
            await SaveAsync(db);

            async Task<BlobClient> Put(string owner, ArtifactAddress key, Guid? lease = null)
            {
                var ticket = await files.UploadAsync(key, owner, lease, _ct);
                await new BlobClient(ticket.Uri).UploadAsync(BinaryData.FromString("test"), cancellationToken: _ct);
                return new BlobClient(files.Read(key, owner, lease));
            }
            async Task<bool> Step()
            {
                await using var fresh = database.Open();
                return await new RequesterCleanup(fresh, files, database.Clock).ProcessOneAsync(_ct);
            }
            Task<Entity.ReviewRequest> Status() =>
                db.ReviewRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id, _ct);

            var keep = await Put(Provider, model);
            var original = await Put(Requester, model);
            var outputKey = new ArtifactAddress(task.Id, job.Id, TaskUploadFileType.Output, "y", "npy");
            var lease = new Entity.ExecutionLease
            {
                SubtaskId = job.Id, DeviceId = worker.Id, ProviderUserId = Provider,
                AcquiredAtUtc = Now, ExpiresAtUtc = Now.AddHours(2)
            };
            var output = await Put(Requester, outputKey, lease.Id);
            var previous = await Put(Requester, outputKey, Guid.NewGuid());
            var otherOutput = await Put(Provider, outputKey, lease.Id);
            var deleted = new List<BlobClient> { original, output, previous };
            foreach (var (slot, extension) in new[]
                { ("checkpoint","ckpt"), ("optimizer","onnx"), ("eval","onnx"), ("program","onnx"), ("manifest","json") })
                deleted.Add(await Put(Requester, new(task.Id, job.Id, TaskUploadFileType.Model, slot, extension)));
            foreach (var (kind, name, extension) in new[]
                { (TaskUploadFileType.PlanStage,"stage","onnx"), (TaskUploadFileType.CheckpointShard,"weights","safetensors"),
                  (TaskUploadFileType.Output,"adapter","safetensors"), (TaskUploadFileType.Output,"activation","igpa") })
                deleted.Add(await Put(Requester, new(task.Id, job.Id, kind, name, extension), lease.Id));
            var template = Guid.NewGuid();
            deleted.Add(await Put(Requester, new(template, Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx")));
            deleted.Add(await Put(Requester, new(template, Guid.NewGuid(), TaskUploadFileType.Input, "photo", "png")));
            var urls = new TaskUploadUrlService(files, db, database.Clock);
            Task<Uri> ReadModel(string user) =>
                urls.GenerateReadUrlAsync(user, task.Id, job.Id, TaskUploadFileType.Model, "model", "onnx", _ct);
            Require((await new BlobClient(await ReadModel(Requester)).ExistsAsync(_ct)).Value);
            Require(!await Step());
            await db.ReviewRequests.ExecuteUpdateAsync(s => s.SetProperty(r => r.ApprovedAtUtc, Now.AddMinutes(-1)), _ct);
            Require(!await Step());
            await db.ReviewRequests.ExecuteUpdateAsync(s => s.SetProperty(r => r.ApprovedAtUtc, Now), _ct);
            Require(await Step() && (await Status()).DrainStartedAtUtc == null);
            await db.Users.Where(u => u.Id == Requester).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false), _ct);
            await ThrowsAsync<UnauthorizedAccessException>(() => ReadModel(Requester));
            await ThrowsAsync<UnauthorizedAccessException>(() => urls.GenerateUploadUrlAsync(Requester, Guid.NewGuid(), Guid.NewGuid(),
                TaskUploadFileType.Input, "x", "npy", _ct));
            await ThrowsAsync<UnauthorizedAccessException>(() => new ReviewInbox(db, database.Clock).RequestDeletionAsync(Requester, _ct));
            Advance(601);
            Require(await Step() && (await Status()).DrainStartedAtUtc == null);
            await db.Tasks.IgnoreQueryFilters().Where(t => t.Id == task.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, TaskState.Completed), _ct);
            await db.Subtasks.IgnoreQueryFilters().Where(t => t.Id == job.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, SubtaskStatus.Completed), _ct);
            db.ExecutionLeases.Add(lease);
            await SaveAsync(db);
            Advance(601);
            Require(await Step() && (await Status()).DrainStartedAtUtc == null);
            lease.ReleasedAtUtc = Now;
            db.ExecutionLeases.Update(lease);
            var active = new Entity.RegionSession
            {
                Id = Guid.NewGuid(), UserId = Requester, ScopeSha256 = new string('a', 64), UnitPrice = "{}",
                MaxCalls = 1, LastTaskId = task.Id, ExpiresAtUtc = Now.AddSeconds(610)
            };
            db.RegionSessions.Add(active);
            await SaveAsync(db);
            Advance(601);
            Require(await Step() && (await Status()).DrainStartedAtUtc == null);
            var report = new Entity.ReviewRequest
            {
                Id = Guid.NewGuid(), UserId = Requester, RequestedAtUtc = Now,
                TaskId = task.Id, Kind = Entity.ReviewKind.StudioContent
            };
            db.ReviewRequests.Add(report);
            await SaveAsync(db);
            Advance(601);
            Require(await Step() && (await Status()).DrainStartedAtUtc == null);
            await db.ReviewRequests.Where(r => r.Id == report.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResolvedAtUtc, Now), _ct);
            Advance(601);
            Require(await Step() && (await Status()).DrainStartedAtUtc != null);
            Advance(86400);
            Require(!await Step() && (await original.ExistsAsync(_ct)).Value && (await output.ExistsAsync(_ct)).Value);
            // A reapproval must restart the full drain even if the previous schedule has elapsed.
            await db.ReviewRequests.Where(r => r.Id == request.Id).ExecuteUpdateAsync(
                s => s.SetProperty(r => r.ApprovedAtUtc, Now), _ct);
            Advance(301);
            Require(await Step() && (await Status()).DrainStartedAtUtc == Now && (await original.ExistsAsync(_ct)).Value);
            // A hold raised while a batch is pending still prevents deletion.
            await db.ReviewRequests.Where(r => r.Id == report.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResolvedAtUtc, (DateTime?)null), _ct);
            Advance(86701);
            Require(await Step() && (await Status()).DrainStartedAtUtc == null && (await output.ExistsAsync(_ct)).Value);
            await db.ReviewRequests.Where(r => r.Id == report.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResolvedAtUtc, Now), _ct);
            Advance(601);
            var claims = await Task.WhenAll(Step(), Step());
            Require(claims.Any(x => x) && (await Status()).DrainStartedAtUtc == Now);
            Advance(86400);
            Require(!await Step() && (await original.ExistsAsync(_ct)).Value);
            // Abandoned inputs, including uploads that finished during the SAS drain, have no SQL row.
            for (int i = 0; i < RequesterCleanup.BatchSize; i++)
                await Put(Requester, new(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Input, "x", "npy"));
            Advance(301);
            // A moderation hold committed during enumeration must stop the first delete.
            barrier.AfterList = () => db.ReviewRequests.Where(r => r.Id == report.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResolvedAtUtc, (DateTime?)null), _ct);
            Require(await Step() && barrier.AfterList == null && (await Status()).DrainStartedAtUtc == null);
            foreach (var file in deleted) Require((await file.ExistsAsync(_ct)).Value);
            await db.ReviewRequests.Where(r => r.Id == report.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResolvedAtUtc, Now), _ct);
            Advance(601);
            Require(await Step() && (await Status()).DrainStartedAtUtc == Now);
            Advance(86701);
            // Even two consecutive deletes at the same clock tick require separate checks.
            int before = barrier.Deletions;
            barrier.AfterDelete = () => db.ReviewRequests.Where(r => r.Id == report.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResolvedAtUtc, (DateTime?)null), _ct);
            Require(await Step() && barrier.AfterDelete == null && barrier.Deletions == before + 1 &&
                await Status() is { ResolvedAtUtc: null, DrainStartedAtUtc: null });
            await db.ReviewRequests.Where(r => r.Id == report.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResolvedAtUtc, Now), _ct);
            Advance(601);
            Require(await Step() && (await Status()).DrainStartedAtUtc == Now);
            Advance(86701);
            Require(await Step() && (await Status()).ResolvedAtUtc == null);
            Require(await Step() && (await Status()).ResolvedAtUtc == null);
            // An empty page does not authorize completion of a request after reactivation.
            barrier.AfterList = () => db.Users.Where(u => u.Id == Requester)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, true), _ct);
            Require(await Step() && barrier.AfterList == null &&
                await Status() is { ResolvedAtUtc: null, DrainStartedAtUtc: null });
            await db.Users.Where(u => u.Id == Requester).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false), _ct);
            Advance(601);
            Require(await Step() && (await Status()).DrainStartedAtUtc == Now);
            Advance(86701);
            Require(await Step() && (await Status()).ResolvedAtUtc != null && !await Step());
            foreach (var file in deleted) Require(!(await file.ExistsAsync(_ct)).Value);
            Require((await keep.ExistsAsync(_ct)).Value && (await otherOutput.ExistsAsync(_ct)).Value);
            await ThrowsAsync<UnauthorizedAccessException>(() => ReadModel(Requester));
            await ThrowsAsync<UnauthorizedAccessException>(() => ReadModel(Provider));
            await ThrowsAsync<UnauthorizedAccessException>(() => urls.GenerateReadUrlAsync(Requester, task.Id, job.Id,
                TaskUploadFileType.Output, "y", "npy", _ct));
            Require(await db.ExecutionLeases.AsNoTracking().AnyAsync(l => l.Id == lease.Id && l.SubtaskId == job.Id &&
                l.DeviceId == worker.Id && l.ProviderUserId == Provider && l.ReleasedAtUtc != null, _ct));
            var entries = await ProviderListings.History(db, Provider, null, null, null, Guid.Empty, 100).ToListAsync(_ct);
            var history = entries.Single();
            Require(history.TaskId == task.Id && history.Status == SubtaskStatus.Completed && history.CostUsd == 0.0026m);
            var device = (await ProviderListings.DeviceHistory(db, Provider, "preserved", null, Guid.Empty, 100)
                .ToListAsync(_ct)).Single();
            Require(device.Id == job.Id && device.CostUsd == history.CostUsd && device.ParametersJson == "{}");
            Console.WriteLine($"OK SQL + Azurite. Review, inactivity, tasks, lease, session, renewed approval, moderation during listing and between deletes, concurrent claims, SAS drain, {deleted.Count + RequesterCleanup.BatchSize} owner files, restart, reactivation and provider history.");
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }
}
