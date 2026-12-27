using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.ExecutionPlans.Infrastructure;

internal sealed record StageAttempt(Guid Id, Guid StageId, SubtaskStatus Status, string? Result);
internal sealed partial class PlanStore(AppDbContext db, TimeProvider time, DispatchOptions dispatch)
{
    private sealed record CompilerSpec(string Specification, string Parameters, TaskType Type, int Protocol, int Examples,
        IterationRequirements Requirements);
    private sealed record Submission(Guid? Lease, string? Hash, ExecutionPlanStatus Status);
    private static readonly Func<AppDbContext, Guid, Guid, Guid, string, DateTime, CancellationToken, Task<CompilerSpec?>> Compiler =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, Guid sub, Guid lease, string user, DateTime now, CancellationToken ct) =>
            d.ExecutionLeases.Where(DispatchQueries.SupportsGraph)
                .Where(l => l.Id == lease && l.SubtaskId == sub && l.Subtask.TaskId == job &&
                l.ProviderUserId == user && l.ReleasedAtUtc == null && l.ExpiresAtUtc > now &&
                l.Device.IsConnected && l.Device.ProviderUserId == user && l.Device.Provider.IsActive &&
                l.Subtask.DeviceId == l.DeviceId && l.Subtask.AssignedProviderId == user &&
                (l.Subtask.Status == SubtaskStatus.Assigned || l.Subtask.Status == SubtaskStatus.Executing) &&
                (l.Subtask.Task.Type == TaskType.Inference &&
                    (l.Device.ProtocolVersion >= HardwareCapabilitiesDto.CaptureProtocol ||
                     !l.Subtask.ExecutionSpecJson.Contains(PartitioningOptionsDto.TensorMarker) &&
                     !l.Subtask.ExecutionSpecJson.Contains(KernelProfileDto.Marker) &&
                     !l.Subtask.ExecutionSpecJson.Contains(OnnxPackageDto.CaptureMarker)) || l.Subtask.Task.Type == TaskType.Train &&
                    l.Subtask.ExecutionSpecJson.Contains(CapturedProgramPlan.Marker) &&
                    l.Device.ProtocolVersion >= HardwareCapabilitiesDto.CaptureProtocol) && l.Subtask.ExecutionStageId == null)
             .Select(l => new CompilerSpec(l.Subtask.ExecutionSpecJson, l.Subtask.Params, l.Subtask.Task.Type,
                 l.Device.ProtocolVersion, l.Subtask.ShardCount, new IterationRequirements(l.Subtask.Task.UserId,
                     l.Subtask.Task.Personal, l.Subtask.Task.Mixed, l.Subtask.Task.ReferenceHourly,
                     l.Subtask.Task.ResourceSafetyFactor, l.Subtask.Task.RequiredComputeTops,
                     l.Subtask.Task.RequiredNetworkMbps, l.Subtask.Task.RequiresGpu, l.Subtask.Task.RequiresNpu,
                     l.Subtask.Task.RequiredVideoMemoryBytes)))
                .SingleOrDefault());

    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<Submission?>> Existing =
        EF.CompileAsyncQuery((AppDbContext d, Guid id, CancellationToken ct) =>
            d.ExecutionPlans.Where(p => p.Id == id)
                .Select(p => new Submission(p.CompilerLeaseId, p.SubmissionSha256, p.Status)).SingleOrDefault());

    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<PlanContext?>> Context =
        EF.CompileAsyncQuery((AppDbContext d, Guid id, CancellationToken ct) =>
            (from s in d.Subtasks.TagWith("Onnx.PlanContext")
             join p in d.ExecutionPlans on (s.BatchGroupId ?? s.Id) equals p.Id
             join c in d.Subtasks on p.Id equals c.Id
             where s.Id == id && s.TaskId == p.TaskId && s.Status == SubtaskStatus.Completed &&
                c.TaskId == p.TaskId && c.Status == SubtaskStatus.Completed
             select new PlanContext(p.Id, p.TaskId, s.ExecutionStageId, s.ShardIndex, p.MicroBatchCount,
                p.Status, c.Params, p.Task.RequiresGpu, p.Task.RequiresNpu,
                p.Task.RequiredComputeTops, p.Task.RequiredNetworkMbps, p.Task.ResourceSafetyFactor,
                c.ShardCount, PlanGraph.Metadata(c.ExecutionSpecJson),
                p.Task.Type == TaskType.Train ? CapturedProgramPlan.Read(c.ExecutionSpecJson) : null,
                c.RequiredRamBytes, c.RequiredDiskBytes,
                p.Task.Type == TaskType.Train && s.ExecutionStageId != null && s.ExecutionStage!.IsTerminal
                    ? s.ResultsJson : null, c.ExecutionSpecJson.Contains(PartitioningOptionsDto.TensorMarker),
                p.Task.RequiredVideoMemoryBytes)).SingleOrDefault());

    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<PlanVertex>> Vertices =
        EF.CompileAsyncQuery((AppDbContext d, Guid plan) =>
            d.ExecutionStages.Where(s => s.ExecutionPlanId == plan).OrderBy(s => s.Index)
             .Select(s => new PlanVertex(s.Id, s.Index, s.TopologyLevel, s.ModelBlobUri, s.ModelSha256,
                s.ModelSizeBytes, s.EstimatedPeakMemoryBytes, PlanGraph.Names(s.InputNamesJson),
                PlanGraph.Names(s.OutputNamesJson), PlanGraph.Parents(s.PredecessorIndicesJson), s.IsTerminal)));

    private static readonly Func<AppDbContext, Guid, int, Guid[], IAsyncEnumerable<StageAttempt>> Attempts =
        EF.CompileAsyncQuery((AppDbContext d, Guid group, int batch, Guid[] stages) =>
            d.Subtasks.Where(s => s.BatchGroupId == group && s.ShardIndex == batch && s.ReplacedById == null &&
                s.ExecutionStageId != null && stages.Contains(s.ExecutionStageId.Value))
             .Select(s => new StageAttempt(s.Id, s.ExecutionStageId!.Value, s.Status, s.ResultsJson)));

    private static readonly Func<AppDbContext, Guid, Guid, CancellationToken, Task<int>> TerminalCount =
        EF.CompileAsyncQuery((AppDbContext d, Guid group, Guid stage, CancellationToken ct) =>
            d.Subtasks.Count(s => s.ExecutionStageId == stage && s.BatchGroupId == group &&
                s.Status == SubtaskStatus.Completed && s.ReplacedById == null));

    private static readonly Func<AppDbContext, Guid, Guid, IAsyncEnumerable<Contribution>> Contributions =
        EF.CompileAsyncQuery((AppDbContext d, Guid group, Guid stage) =>
            d.Subtasks.Where(s => s.BatchGroupId == group && s.ExecutionStageId == stage &&
                    s.Status == SubtaskStatus.Completed && s.ReplacedById == null)
                .OrderBy(s => s.ShardIndex).Select(s => new Contribution(s.Id, s.ShardIndex, s.ResultsJson)));
    internal sealed record Contribution(Guid Subtask, int Rank, string? Result);

    public Task<PlanReceipt> SubmitAsync(string user, ExecutionPlanSubmissionDto plan, CancellationToken ct)
    {
        if (plan.LeaseId == Guid.Empty || string.IsNullOrWhiteSpace(user)) throw new UnauthorizedAccessException();
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan, PlanGraph.Json)));
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            try
            {
                // Use the same lock order as dispatch. Failed authorization rolls back this write.
                var now = time.GetUtcNow().UtcDateTime;
                var locked = await db.Tasks.Where(t => t.Id == plan.TaskId && t.Status != TaskState.Completed &&
                        t.Status != TaskState.Failed && (t.Type == TaskType.Inference || t.Type == TaskType.Train))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.UpdatedAt, now), token);
                if (locked != 1) throw new UnauthorizedAccessException();
                var compiler = await Compiler(db, plan.TaskId, plan.CompilerSubtaskId, plan.LeaseId, user,
                    time.GetUtcNow().UtcDateTime, token) ?? throw new UnauthorizedAccessException();
                var target = compiler.Requirements;
                var existing = await Existing(db, plan.CompilerSubtaskId, token);
                // An acknowledged V4 plan never had a source profile. A lost
                // response can be replayed only by the authenticated, live
                // lease, byte-for-byte, without accepting a new unproved plan.
                bool legacyReplay = existing?.Lease == plan.LeaseId && existing.Hash == digest &&
                    plan.SourceKernelProfile == null && !compiler.Specification.Contains(KernelProfileDto.Marker, StringComparison.Ordinal);
                PlanGraph.ValidateContract(plan, compiler.Specification, compiler.Parameters, compiler.Protocol, compiler.Examples,
                    !legacyReplay && KernelProfileDto.ReservesAccelerator(target.Gpu, target.Npu, target.VideoBytes));
                var training = compiler.Type == TaskType.Train
                    ? CapturedProgramPlan.Read(compiler.Specification).BindWorkload(plan) : null;
                if (existing?.Lease == plan.LeaseId)
                {
                    if (existing.Hash != digest) throw new InvalidOperationException("The submitted plan has changed.");
                    return new PlanReceipt(plan.CompilerSubtaskId, existing.Status, plan.Stages.Count);
                }
                if (IterationProgram.Repeats(plan.Stages))
                    await CheckIterationCapacityAsync(plan, compiler.Requirements, now, token);
                // A failed compiler may have submitted metadata and disappeared before acknowledgment.
                // Only an unstarted, expired submission can be superseded. No execution is ever removed.
                if (existing != null)
                {
                    if (existing.Status != ExecutionPlanStatus.Ready ||
                        await db.ExecutionPlans.Where(p => p.Id == plan.CompilerSubtaskId && p.TaskId == plan.TaskId &&
                                p.Status == ExecutionPlanStatus.Ready && p.CompilerLeaseId == existing.Lease)
                            .ExecuteDeleteAsync(token) != 1)
                        throw new InvalidOperationException("The plan has already started.");
                }
                // Bind the dataset identity or verified feed selection before any
                // stage can be released. A replay has already returned above.
                string? bound = training switch
                {
                    null => PlanGraph.BindSlices(compiler.Specification, plan.SliceInputNames, plan.SourceKernelProfile),
                    { TrainingRound.Index: 0 } => JsonSerializer.Serialize(training, PlanGraph.Json),
                    _ => null
                };
                if (bound != null)
                {
                    if (await db.Subtasks.Where(s => s.Id == plan.CompilerSubtaskId && s.TaskId == plan.TaskId &&
                            s.ExecutionSpecJson == compiler.Specification).ExecuteUpdateAsync(
                            setters => setters.SetProperty(s => s.ExecutionSpecJson, bound), token) != 1)
                        throw new DbUpdateConcurrencyException("The compiler specification changed during compilation.");
                }
                var entity = new ExecutionPlan
                {
                    Id = plan.CompilerSubtaskId, CompilerLeaseId = plan.LeaseId, TaskId = plan.TaskId,
                    SourceModelSha256 = plan.SourceModelSha256.ToLowerInvariant(), SubmissionSha256 = digest,
                    Status = ExecutionPlanStatus.Ready, MicroBatchCount = plan.MicroBatchCount, CreatedAtUtc = now,
                    Stages = plan.Stages.Select(s => new ExecutionStage
                    {
                        Index = s.Index, TopologyLevel = s.TopologyLevel, ModelBlobUri = s.ModelBlobUri,
                        ModelSha256 = s.ModelSha256.ToLowerInvariant(), ModelSizeBytes = s.ModelSizeBytes,
                        EstimatedPeakMemoryBytes = s.EstimatedPeakMemoryBytes, IsTerminal = s.IsTerminal,
                        InputNamesJson = JsonSerializer.Serialize(s.InputNames, PlanGraph.Json),
                        OutputNamesJson = JsonSerializer.Serialize(s.OutputNames, PlanGraph.Json),
                        PredecessorIndicesJson = JsonSerializer.Serialize(s.PredecessorIndices, PlanGraph.Json)
                    }).ToList()
                };
                db.ExecutionPlans.Add(entity);
                await db.SaveChangesAsync(token);
                await tx.CommitAsync(token);
                return new PlanReceipt(entity.Id, entity.Status, entity.Stages.Count);
            }
            finally { db.ChangeTracker.Clear(); }
        }, ct);
    }

    public Task<PlanContext?> GetContextAsync(Guid id, CancellationToken ct) => Context(db, id, ct);
    public async Task<PlanVertex[]> GetVerticesAsync(Guid plan, CancellationToken ct) =>
        await Vertices(db, plan).ToArrayAsync(ct);
    public async Task<Dictionary<Guid, StageAttempt>> GetAttemptsAsync(PlanContext plan, Guid[] stages, CancellationToken ct) =>
        await Attempts(db, plan.PlanId, plan.Batch, stages).ToDictionaryAsync(a => a.StageId, cancellationToken: ct);
    public async Task<bool> IsFinalAsync(PlanContext plan, Guid stage, CancellationToken ct) =>
        await TerminalCount(db, plan.PlanId, stage, ct) == plan.Batches;

    internal async Task<Contribution[]?> PriorAsync(PlanContext plan, Guid stage, CancellationToken ct) =>
        await TerminalCount(db, plan.PlanId, stage, ct) != plan.Batches - 1 ? null :
            await Contributions(db, plan.PlanId, stage).ToArrayAsync(ct);

    public async Task TransitionAsync(PlanContext context, ExecutionPlanStatus next, CancellationToken ct)
    {
        DateTime? finished = next == ExecutionPlanStatus.Completed ? time.GetUtcNow().UtcDateTime : null;
        int rows = await db.ExecutionPlans.Where(p => p.Id == context.PlanId && p.TaskId == context.TaskId &&
                p.Status == context.Status)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, next).SetProperty(p => p.CompletedAtUtc, finished), ct);
        if (rows != 1) throw new DbUpdateConcurrencyException("Execution plan transition lost.");
    }

    public void Add(Subtask subtask) => db.Subtasks.Add(subtask);
}
