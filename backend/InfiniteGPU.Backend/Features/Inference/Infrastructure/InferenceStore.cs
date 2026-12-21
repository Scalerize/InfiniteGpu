using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Inference.Infrastructure;

internal sealed class InferenceStore(AppDbContext db, TimeProvider time, IOptions<InferenceOptions> options) : IInferenceStore
{
    private sealed record Previous(Guid Id, Guid? Batch, int Index, int Count, string Request, string Parameters);

    // Three bounded projections avoid multiplying an N-input model by its M outputs.
    private static readonly Func<AppDbContext, string, Guid, CancellationToken, Task<Definition?>> Template =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid id, CancellationToken ct) =>
            d.Tasks.AsNoTracking().AsSplitQuery().Where(t => t.Id == id && t.UserId == owner && t.User.IsActive &&
                    t.FillBindingsViaApi && t.Type == TaskType.Inference && t.OnnxModelBlobUri != null)
                .Select(t => new Definition(t.Id, t.OnnxModelBlobUri!,
                    t.InferenceBindings.OrderBy(i => i.TensorName).ThenBy(i => i.Id)
                        .Select(i => new Input(i.TensorName, i.PayloadType)).ToList(),
                    t.OutputBindings.OrderBy(o => o.TensorName).ThenBy(o => o.Id)
                        .Select(o => new Output(o.TensorName, o.PayloadType, o.FileFormat)).ToList())).SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid, string[], IAsyncEnumerable<Previous>> Replays =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid id, string[] keys) =>
            d.Subtasks.Where(s => s.TaskId == id && s.Task.UserId == owner && s.Task.User.IsActive &&
                    s.ClientRequestId != null && keys.Contains(s.ClientRequestId))
                .OrderBy(s => s.ShardIndex).ThenBy(s => s.Id)
                .Select(s => new Previous(s.Id, s.BatchGroupId, s.ShardIndex, s.ShardCount, s.ClientRequestId!, s.Params)));

    private static readonly Func<AppDbContext, string, Guid[], IAsyncEnumerable<Snapshot>> Results =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid[] ids) =>
            d.Subtasks.Where(s => ids.Contains(s.Id) && s.Task.UserId == owner && s.Task.User.IsActive &&
                    s.Task.Type == TaskType.Inference)
                .Select(s => new Snapshot(s.Id, s.TaskId, s.Status, s.ResultsJson, s.FailureReason,
                    s.ExecutionLeases.Where(l => l.ReleasedAtUtc != null && l.DeviceId == s.DeviceId &&
                            l.ProviderUserId == s.AssignedProviderId)
                        .OrderByDescending(l => l.AcquiredAtUtc).ThenByDescending(l => l.ReleasedAtUtc)
                        .Select(l => (Guid?)l.Id).FirstOrDefault())));

    private static readonly Func<AppDbContext, string, Guid, CancellationToken, Task<int>> Pending =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid task, CancellationToken ct) =>
            d.Subtasks.Count(s => s.TaskId == task && s.Task.UserId == owner &&
                (s.Status == SubtaskStatus.Pending || s.Status == SubtaskStatus.Executing || s.Status == SubtaskStatus.Assigned)));

    public async Task<Definition> DescribeAsync(string owner, Guid taskId, CancellationToken ct) =>
        await Template(db, owner, taskId, ct) ?? throw new KeyNotFoundException();

    public Task<Snapshot[]> ReadAsync(string owner, Guid[] ids, CancellationToken ct) =>
        Results(db, owner, ids).ToArrayAsync(ct).AsTask();

    public async Task<Accepted> QueueAsync(string owner, Submission request, long binaryBytes, CancellationToken ct)
    {
        Guid taskId = request.TaskId;
        string[] keys = request.Jobs.Select(j => j.Request).ToArray();
        int count = keys.Length;
        var now = time.GetUtcNow().UtcDateTime;
        // A single, parameterized INSERT/SELECT keeps uploads of 1024 examples at the same SQL command count as one.
        string payload = JsonSerializer.Serialize(request.Jobs, InferenceRequest.Json);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            // Serialize admission with dispatch/cancellation on the parent. Disposal rolls back status on a replay.
            int locked = await db.Tasks.Where(t => t.Id == taskId && t.UserId == owner && t.User.IsActive &&
                    t.User.Balance > 0 && t.Type == TaskType.Inference && t.FillBindingsViaApi && t.Status != TaskState.Failed)
                .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Status, TaskState.InProgress)
                    .SetProperty(t => t.UpdatedAt, now).SetProperty(t => t.CompletedAt, (DateTime?)null)
                    .SetProperty(t => t.CompletionPercent, 0m), token);
            var prior = await Replays(db, owner, taskId, keys).ToArrayAsync(token);
            if (prior.Length > 0) return Replay(request, prior);
            if (locked != 1) throw new InsufficientBalance();
            if (await Pending(db, owner, taskId, token) > options.Value.MaxQueuedPerTask - count) throw new QueueFull();

            // Every JSON value is a parameter. Only immutable model and resource columns flow from the parent.
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [Subtasks] ([Id],[TaskId],[BatchGroupId],[Cooperative],[ShardIndex],[ShardCount],
                    [ClientRequestId],[RequiredRamBytes],[RequiredVideoMemoryBytes],[RequiredDiskBytes],[RequiredComputeTops],
                    [RequiredNetworkMbps],[RequiresGpu],[RequiresNpu],[ResourceSafetyFactor],[Status],[Progress],[Params],
                    [ExecutionSpecJson],[OnnxModelBlobUri],[CreatedAt],[RequiresReassignment])
                SELECT j.[id],t.[Id],{request.Batch},0,j.[idx],{count},j.[key],
                    t.[RequiredRamBytes]+{binaryBytes},t.[RequiredVideoMemoryBytes],t.[RequiredDiskBytes]+{binaryBytes},
                    t.[RequiredComputeTops],t.[RequiredNetworkMbps],t.[RequiresGpu],t.[RequiresNpu],t.[ResourceSafetyFactor],
                    0,0,j.[parameters],j.[spec],t.[OnnxModelBlobUri],{now},0
                FROM [Tasks] AS t
                CROSS JOIN OPENJSON({payload}) WITH (
                    [id] uniqueidentifier 'strict $.id', [idx] int 'strict $.index', [key] nvarchar(128) 'strict $.request',
                    [parameters] nvarchar(max) 'strict $.parameters', [spec] nvarchar(max) 'strict $.spec'
                ) AS j
                WHERE t.[Id]={taskId} AND t.[UserId]={owner} AND t.[FillBindingsViaApi]=1
                """, token);
            if (inserted != count) throw new InvalidOperationException("The whole batch must be admitted atomically.");
            await tx.CommitAsync(token);
            return new Accepted(request.Batch, request.Jobs.Select(j => j.Id).ToArray(), false);
        }, ct);
    }

    private static Accepted Replay(Submission request, Previous[] prior)
    {
        if (prior.Length != request.Jobs.Length || prior[0].Batch.HasValue != request.Batch.HasValue)
            throw new InconsistentReplay();
        var ids = new Guid[prior.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            var previous = prior[i];
            var job = request.Jobs[i];
            if (previous.Batch != prior[0].Batch || previous.Index != i || previous.Count != ids.Length ||
                previous.Request != job.Request || !Equivalent(previous.Parameters, job.Parameters))
                throw new InconsistentReplay();
            ids[i] = previous.Id;
        }
        return new Accepted(prior[0].Batch, ids, true);
    }

    private static bool Equivalent(string oldValue, string current)
    {
        if (oldValue == current) return true;
        // Legacy tasks kept the order of the user-supplied tensor names.
        try
        {
            if (JsonNode.Parse(oldValue)?["inference"]?["bindings"] is not JsonArray before ||
                JsonNode.Parse(current)?["inference"]?["bindings"] is not JsonArray after || before.Count != after.Count)
                return false;
            return before.OrderBy(x => (string?)x?["tensorName"], StringComparer.Ordinal).Zip(after)
                .All(pair => JsonNode.DeepEquals(pair.First, pair.Second));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
    }
}
