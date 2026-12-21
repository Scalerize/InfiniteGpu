using System.Text.Json;
using InfiniteGPU.DispatchTests;

namespace InfiniteGPU.ExecutionTests;

internal sealed class PlanScenarios(TestDatabase database)
{
    internal const string Owner = "local-requester", Provider = "local-provider";
    internal const long GiB = 1L << 30;
    private readonly CancellationToken _ct = database.Token;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Step(Guid Id, int Stage, int Batch, string Params, string Spec);
    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<Step>> Ready =
        EF.CompileAsyncQuery((AppDbContext d, Guid plan) => d.Subtasks.Where(s => s.BatchGroupId == plan &&
            s.Status == SubtaskStatus.Pending).OrderBy(s => s.ShardIndex).ThenBy(s => s.ExecutionStage!.Index)
            .Select(s => new Step(s.Id, s.ExecutionStage!.Index, s.ShardIndex, s.Params, s.ExecutionSpecJson)));
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<ExecutionPlanStatus>> Status =
        EF.CompileAsyncQuery((AppDbContext d, Guid id, CancellationToken ct) =>
            d.ExecutionPlans.Where(p => p.Id == id).Select(p => p.Status).Single());

    public async Task RunAsync()
    {
        await using var db = database.Open();
        db.Users.AddRange(new Entity.ApplicationUser { Id = Owner, Balance = 20m },
            new Entity.ApplicationUser { Id = Provider, Balance = 10m });
        await db.SaveChangesAsync(_ct);
        db.ChangeTracker.Clear();
        var hardware = new HardwareCapabilitiesDto
        {
            ProtocolVersion = 2, ExecutionProvider = "cpu", CpuEstimatedTops = 5, MaxConcurrentTasks = 2,
            AvailableDiskBytes = 20 * GiB, TotalDiskBytes = 32 * GiB,
            TotalRamBytes = 12 * GiB, AvailableRamBytes = 10 * GiB,
            NetworkDownloadMbps = 40, NetworkUploadMbps = 20, NetworkLatencyMs = 10
        };
        var worker = Present(await database.Registry(db).JoinAsync(Provider, "plan-worker", "plan-socket", hardware, _ct));
        var small = await RunPlanAsync(worker, 1, true);
        var large = await RunPlanAsync(worker, 1024, false);
        Require(small == large);
        await RunPlanAsync(worker, 10, true);
        Console.WriteLine($"PASS bounded ONNX DAG, ready reads {small}/{large} for 1/1024 batches, " +
            "split inputs, concurrent joins, transaction rollback, lease and replay.");
    }

    private async Task<int> RunPlanAsync(WorkerConnection worker, int batches, bool finish)
    {
        await using var db = database.Open();
        var plans = new ExecutionPlanService(db, database.Clock);
        var service = database.Service(db, plans: plans);
        var job = new Entity.Task
        {
            Type = TaskType.Inference, UserId = Owner, Name = "DAG", OnnxModelBlobUri = "local.onnx",
            CreatedAt = database.Clock.GetUtcNow().UtcDateTime, RequiredRamBytes = GiB
        };
        var compiler = new Subtask
        {
            Task = job, TaskId = job.Id, CreatedAt = job.CreatedAt, RequiredRamBytes = GiB,
            RequiredDiskBytes = GiB, OnnxModelBlobUri = job.OnnxModelBlobUri,
            ExecutionSpecJson = JsonSerializer.Serialize(new { runMode = "compile",
                partitioning = new PartitioningOptionsDto { Enabled = true, RequestedStageCount = 4,
                    MicroBatchCount = batches, TargetStageMemoryBytes = GiB } }, Json),
            Params = """{"inference":{"bindings":[{"tensorName":"x","payloadType":"Json","payload":"[1,2]"},{"tensorName":"y","payloadType":"Json","payload":"[3,4]"}],"outputs":[{"tensorName":"z","payloadType":"Binary","fileFormat":"npy"}]}}"""
        };
        db.Subtasks.Add(compiler);
        await db.SaveChangesAsync(_ct);
        db.ChangeTracker.Clear();
        async Task<WorkerLease> Acquire(Guid id)
        {
            var a = Present(await service.AcceptSubtaskAsync(id, Provider, worker.Id, _ct));
            return new(id, a.LeaseId, worker.Id, Provider, a.ConnectionId);
        }

        WorkerLease first = await Acquire(compiler.Id);
        var hash = new string('b', 64);
        ExecutionStageSubmissionDto Stage(int i, int[] parents, string[] inputs, string output) => new()
        {
            Index = i, PredecessorIndices = parents, TopologyLevel = i is 1 or 2 ? 1 : i == 3 ? 2 : 0,
            InputNames = inputs, OutputNames = [output], IsTerminal = i == 3,
            ModelBlobUri = ArtifactReference.Create(job.Id, compiler.Id, TaskUploadFileType.PlanStage, $"stage-{i}", "onnx"),
            ModelSha256 = hash, ModelSizeBytes = 20, EstimatedPeakMemoryBytes = 64 * 1024 * 1024
        };
        ExecutionPlanSubmissionDto Plan(Guid lease, string last = "z", string source = "a") => new()
        {
            TaskId = job.Id, CompilerSubtaskId = compiler.Id, LeaseId = lease, MicroBatchCount = batches,
            SourceModelSha256 = new string(source[0], 64),
            Stages = [Stage(0, [], ["x"], "h"), Stage(1, [0], ["h", "y"], "a"),
                Stage(2, [0], ["h"], "b"), Stage(3, [1,2], ["a","b"], last)]
        };
        var proposal = Plan(first.LeaseId);
        await ThrowsAsync<UnauthorizedAccessException>(() => plans.SubmitAsync(Owner, proposal, _ct));
        await ThrowsAsync<UnauthorizedAccessException>(() => plans.SubmitAsync(Provider, Plan(Guid.NewGuid()), _ct));
        await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Provider, Plan(first.LeaseId, "wrong-output"), _ct));
        Require((await plans.SubmitAsync(Provider, proposal, _ct)).StageCount == 4);
        Require((await plans.SubmitAsync(Provider, proposal, _ct)).Status == ExecutionPlanStatus.Ready);
        await ThrowsAsync<InvalidOperationException>(() => plans.SubmitAsync(Provider, Plan(first.LeaseId, source: "d"), _ct));
        Require(!(await Ready(db, compiler.Id).AnyAsync(_ct)));

        SubmitResultDto Result(WorkerLease lease, int stage, string? sha = null)
        {
            var output = stage switch { 0 => "h", 1 => "a", 2 => "b", _ => "z" };
            string format = stage == 3 ? "npy" : "igt";
            return new SubmitResultDto
            {
                LeaseId = lease.LeaseId, SubtaskId = lease.SubtaskId, CompletedAtUtc = database.Clock.GetUtcNow(),
                Metrics = new ExecutionMetricsDto { Device = "cpu", MemoryGBytes = 0.5, DurationSeconds = 0 },
                Outputs = stage < 0 ? Array.Empty<object>() : new[] { new
                {
                    tensorName = output, payloadType = "Binary", format, sha256 = sha ?? hash,
                    fileUrl = ArtifactReference.Create(job.Id, lease.SubtaskId, TaskUploadFileType.Output, output, format)
                } }
            };
        }
        database.Sql.Reset();
        var receipt = Result(first, -1);
        Present(await service.CompleteSubtaskAsync(first, receipt, _ct));
        int reads = database.Sql.Statements.Count(s => s.TrimStart().StartsWith("SELECT", StringComparison.Ordinal));
        var current = await Ready(db, compiler.Id).ToArrayAsync(_ct);
        Require(current.Length == Math.Min(batches, 8));
        Require(Present(await service.CompleteSubtaskAsync(first, receipt, _ct)).Replay);
        if (!finish) return reads;
        Require(await Status(db, compiler.Id, _ct) == ExecutionPlanStatus.Running);
        for (int batch = 0; batch < batches; batch++)
        {
            var root = current.Single(s => s.Stage == 0 && s.Batch == batch);
            var active = await Acquire(root.Id);
            await ThrowsAsync<InvalidOperationException>(() => service.CompleteSubtaskAsync(active, Result(active, 0, "missing"), _ct));
            Present(await service.CompleteSubtaskAsync(active, Result(active, 0), _ct));
            var branches = (await Ready(db, compiler.Id).ToArrayAsync(_ct)).Where(s => s.Batch == batch).ToArray();
            Require(branches.Length == 2 && branches[0].Stage == 1 && branches[1].Stage == 2);
            Require(branches[0].Params.Contains(hash) && branches[0].Params.Contains("[3,4]") &&
                !branches[0].Params.Contains("[1,2]"));
            if (batches > 1) Require(branches[0].Spec.Contains("\"sliceInputNames\":[\"y\"]"));
            var left = await Acquire(branches[0].Id);
            var right = await Acquire(branches[1].Id);
            async Task Finish(WorkerLease lease, int i)
            {
                await using var scope = database.Open();
                Present(await database.Service(scope).CompleteSubtaskAsync(lease, Result(lease, i), _ct));
            }
            await Task.WhenAll(Finish(left, 1), Finish(right, 2));
            var last = (await Ready(db, compiler.Id).ToArrayAsync(_ct)).Single(s => s.Batch == batch);
            Require(last.Stage == 3 && last.Params.Contains("npy") && last.Spec.Contains("\"isTerminal\":true"));
            var terminal = await Acquire(last.Id);
            Present(await service.CompleteSubtaskAsync(terminal, Result(terminal, 3), _ct));
            current = await Ready(db, compiler.Id).ToArrayAsync(_ct);
        }
        Require(current.Length == 0 && await Status(db, compiler.Id, _ct) == ExecutionPlanStatus.Completed);
        return reads;
    }
}
