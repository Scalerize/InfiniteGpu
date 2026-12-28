using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Microsoft.AspNetCore.WebUtilities;
using RegionTask = InfiniteGPU.Backend.Features.Tasks.Endpoints.TaskEndpoints.CreateTaskRequest;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task CheckRegionSourceRefusalsAsync(AppDbContext db, HttpClient http, string path, string token,
        string other, RegionBlobHeaders fixture, RegionSubmission<RegionTask> submission, RunTarget target,
        Guid? winningSubtask)
    {
        var hint = submission.Workload!;
        var proposed = hint.Reuse!;
        var before = (await FinancialStateAsync(db)).Reserved;
        var session = Present(await RegionStore.Find(db, Requester, target, Guid.Parse(submission.QuoteId), _ct));
        if (target == RunTarget.Network)
        {
            var trace = new SqlTrace { CaptureSelectTag = "Regions.Sources" };
            await using var reads = database.Open(trace);
            var grant = new RegionGrant(session, FrozenPrice.Restore(session.UnitPrice), 2, 32, hint);
            await grant.FindSourcesAsync(reads, Requester, target, _ct);
            var sql = trace.Statements.Single(statement => statement.Contains("Regions.Sources"));
            Require(trace.Statements.Length == 2 && trace.Statements.Count(s => s.Contains("Regions.OutputLease")) == 1 &&
                sql.Contains("ExecutionSpecJson") && sql.Contains("LastTaskId") && sql.Contains("ReviewRequests") &&
                !sql.Contains("UnitPrice"));
            await trace.InspectPlanAsync("Region predecessor", reads, _ct);
            trace.Reset();
            trace.CaptureSelectTag = "Regions.OutputLease";
            var producer = winningSubtask ?? throw new InvalidOperationException("No winning output lease.");
            var lease = await RegionSources.Producer(reads, Requester, proposed.PreviousTaskId, producer,
                session.ExpiresAtUtc, _ct);
            Require(lease.HasValue && trace.Statements is [var physical] && physical.Contains("ExecutionLeases") &&
                physical.Contains("ReviewRequests") && !physical.Contains("ExecutionSpecJson"));
            await trace.InspectPlanAsync("Region winning output lease", reads, _ct);
            // Even a forged snapshot with the right ids cannot read another account's preceding task.
            var foreign = new Entity.RegionSession
            {
                Id = session.Id, UserId = Other, Target = target, LastTaskId = session.LastTaskId,
                ScopeSha256 = session.ScopeSha256, UnitPrice = session.UnitPrice, ExpiresAtUtc = session.ExpiresAtUtc
            };
            await ThrowsAsync<AdmissionException>(() => new RegionGrant(foreign, grant.Unit, 2, 32, hint)
                .FindSourcesAsync(reads, Other, target, _ct));
            trace.Reset();
            await ThrowsAsync<OperationCanceledException>(() =>
                grant.FindSourcesAsync(reads, Requester, target, new CancellationToken(canceled: true)));
            Require(trace.Statements.Length == 0);
        }

        async Task CheckAsync(RegionWorkload workload, HttpStatusCode expected = HttpStatusCode.PreconditionFailed,
            string? auth = null)
        {
            using var response = await HostRequestAsync(http, path + "region", auth ?? token,
                submission with { Workload = workload });
            Require(response.StatusCode == expected, $"Unexpected region source response {response.StatusCode}.");
            if (expected == HttpStatusCode.PreconditionFailed)
                Require((await response.Content.ReadFromJsonAsync<JsonElement>(_ct))
                    .GetProperty("error").GetString() == RegionSourceReuse.Unavailable);
        }
        await CheckAsync(hint, HttpStatusCode.Conflict, other);
        await CheckAsync(hint with { Reuse = proposed with { PreviousTaskId = Guid.NewGuid() } });
        await CheckAsync(hint with { Sources = hint.Sources! with { Inputs = [new string('f', 64)] } });
        await CheckAsync(hint with { Sources = hint.Sources! with { Graph = new string('f', 64) } });
        if (proposed.Outputs != null)
        {
            await CheckAsync(hint with { Reuse = proposed with { Outputs = [new(0, "other")] } });
            await CheckAsync(hint with { Reuse = proposed with { Inputs = [0] } }, HttpStatusCode.UnprocessableEntity);
            foreach (RegionOutputReference[] invalid in new RegionOutputReference[][]
            {
                [], [new(1, "y")], [new(-1, "y")], [new(0, "y"), new(0, "y")],
                [new(0, "")], [new(0, "y\n")], [null!]
            })
                await CheckAsync(hint with { Reuse = proposed with { Outputs = invalid } }, HttpStatusCode.UnprocessableEntity);
            try
            {
                foreach (var state in new[] { "changed", "expired", "deleted", "resized" })
                {
                    fixture.OutputState = state;
                    await CheckAsync(hint);
                }
            }
            finally { fixture.OutputState = null; }
        }
        foreach (var invalid in new RegionSourceReuse[]
        {
            new(proposed.PreviousTaskId, false, []), new(proposed.PreviousTaskId, true, [0, 0]),
            new(proposed.PreviousTaskId, true, [-1]), new(proposed.PreviousTaskId, true, [1]),
            new(submission.Task.TaskId, true, [0]), new(Guid.Empty, true, [])
        })
            await CheckAsync(hint with { Reuse = invalid }, HttpStatusCode.UnprocessableEntity);
        try
        {
            foreach (var state in new[] { "changed", "expired", "deleted" })
            {
                fixture.SourceState = state;
                await CheckAsync(hint);
            }
        }
        finally { fixture.SourceState = null; }
        var deletion = new Entity.ReviewRequest
        {
            Id = Guid.NewGuid(), UserId = Requester, Kind = Entity.ReviewKind.AccountDeletion,
            RequestedAtUtc = Now, ApprovedAtUtc = Now
        };
        db.ReviewRequests.Add(deletion);
        await SaveAsync(db);
        try { await CheckAsync(hint); }
        finally { await db.ReviewRequests.Where(r => r.Id == deletion.Id).ExecuteDeleteAsync(_ct); }
        var after = Present(await RegionStore.Find(db, Requester, target, session.Id, _ct));
        Require(session.Sequence == 1 && session.Sequence == after.Sequence &&
            session.RemainingBytes == after.RemainingBytes && (await FinancialStateAsync(db)).Reserved == before);
    }

    private async Task CheckRegionSourceReadsAsync(ITaskUploadUrlService urls, RegionBlobHeaders fixture,
        RegionSubmission<RegionTask> submission, RegionTask previous, string owner, Guid? winningSubtask)
    {
        var job = submission.Task;
        var id = job.InitialSubtaskId!.Value;
        foreach (var (type, name, ext) in new[]
        {
            (TaskUploadFileType.Model, "model", "onnx"), (TaskUploadFileType.Input, "x", "npy")
        })
        {
            Task<Uri> Read(string user) => urls.GenerateReadUrlAsync(user, job.TaskId, id, type, name, ext, _ct);
            var url = await Read(owner);
            var output = winningSubtask.HasValue && type == TaskUploadFileType.Input;
            var prefix = output ? $"/{previous.TaskId:N}/{winningSubtask:N}/" :
                $"/{previous.TaskId:N}/{previous.InitialSubtaskId:N}/source/";
            Require(url.IsLoopback && url.AbsolutePath.Contains(prefix) &&
                (!output || !url.AbsolutePath.Contains("/source/")) && QueryHelpers.ParseQuery(url.Query)["sp"] == "r");
            await ThrowsAsync<UnauthorizedAccessException>(() => Read(Other));
            if (owner != Requester)
                await ThrowsAsync<UnauthorizedAccessException>(() => urls.GenerateReadUrlAsync(owner, previous.TaskId,
                    previous.InitialSubtaskId!.Value, type, name, ext, _ct));
            await ThrowsAsync<UnauthorizedAccessException>(() =>
                urls.GenerateUploadUrlAsync(Requester, job.TaskId, id, type, name, ext, _ct));
            try
            {
                foreach (var state in new[] { "changed", "expired", "deleted" })
                {
                    if (output) fixture.OutputState = state;
                    else fixture.SourceState = state;
                    await ThrowsAsync<UnauthorizedAccessException>(() => Read(owner));
                }
            }
            finally { fixture.SourceState = fixture.OutputState = null; }
        }
    }
}
