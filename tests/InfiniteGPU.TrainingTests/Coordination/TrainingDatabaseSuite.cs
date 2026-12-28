using System.Data;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using ApplicationUser = InfiniteGPU.Backend.Data.Entities.ApplicationUser;
using Device = InfiniteGPU.Backend.Data.Entities.Device;
using Subtask = InfiniteGPU.Backend.Data.Entities.Subtask;
using TaskEntity = InfiniteGPU.Backend.Data.Entities.Task;
using TaskStatus = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Training.SqlTests;

internal sealed class TrainingDatabaseSuite
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TrainingSqlRecorder _recorder = new();
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly string _connection;
    private readonly Guid[] _devices = Enumerable.Range(0, 65).Select(_ => Guid.NewGuid()).ToArray();
    private const string Dataset = """{"training":{"inputs":[{"tensorName":"features"}],"outputs":[{"tensorName":"target"}]}}""";

    private TrainingDatabaseSuite(string database)
    {
        _connection = $@"Server=(localdb)\MSSQLLocalDB;Database={database};Integrated Security=True;Encrypt=False;Pooling=False";
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(_connection)
            .AddInterceptors(_recorder)
            .Options;
    }

    internal static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new NotSupportedException("The SQL suite targets SQL Server LocalDB.");
        var database = $"InfiniteGPU_TrainingTests_{Guid.NewGuid():N}";
        var suite = new TrainingDatabaseSuite(database);
        await using var db = new AppDbContext(suite._options);
        if (!await db.Database.EnsureCreatedAsync()) throw new InvalidOperationException("The test database already exists.");
        try
        {
            await suite.SeedAsync(db);
            await suite.VerifyAsync(2);
            await suite.VerifyAsync(64);
            await suite.VerifyConcurrencyAsync();
            await suite._recorder.ExplainAsync(suite._connection);
        }
        finally
        {
            if (db.Database.GetDbConnection().Database == database && database.StartsWith("InfiniteGPU_TrainingTests_", StringComparison.Ordinal))
                await db.Database.EnsureDeletedAsync();
        }
    }

    private async Task SeedAsync(AppDbContext db)
    {
        db.Users.Add(new ApplicationUser { Id = "training-owner", UserName = "local-test" });
        db.Devices.AddRange(_devices.Select((id, i) => new Device
        {
            Id = id, DeviceIdentifier = $"synthetic-{i}", ProviderUserId = "training-owner"
        }));
        var history = new TaskEntity { Type = TaskType.Inference, UserId = "training-owner" };
        db.Tasks.Add(history);
        // Give the optimizer unrelated batches so a barrier cannot accidentally use another task.
        for (var i = 0; i < 2048; ++i)
            history.Subtasks.Add(new Subtask { BatchGroupId = Guid.NewGuid(), TaskId = history.Id, Params = "{}" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private async Task<(Guid TaskId, Guid[] Workers)> SeedGroupAsync(int count)
    {
        await using var db = new AppDbContext(_options);
        var task = new TaskEntity
        {
            UserId = "training-owner", Type = TaskType.Train, Status = TaskStatus.InProgress,
            RequiredRamBytes = 123456, RequiredDiskBytes = 12345, ResourceSafetyFactor = .7m,
            RequiredComputeTops = 2, RequiredNetworkMbps = 1, OnnxModelBlobUri = "training.onnx"
        };
        var group = Guid.NewGuid();
        var round = TrainingShardPlanner.FirstRound(5, 2);
        var workers = new Guid[count];
        for (var i = 0; i < count; ++i)
        {
            var id = workers[i] = Guid.NewGuid();
            var spec = new
            {
                runMode = "training", onnxModelUrl = "training.onnx", optimizerModelUrl = "optimizer.onnx",
                checkpointUrl = "checkpoint", evalModelUrl = "eval.onnx", trainingRound = round,
                trainConfig = new
                {
                    epochs = 5, batchSize = 3, gradientAccumulationSteps = 2, learningRate = 0.1m,
                    distributed = new DistributedTrainingOptionsDto { Enabled = true, WorkerCount = count, LocalEpochs = 2 }
                },
                shard = new { index = i, count, fraction = 1m / count }
            };
            var report = WorkerReport(round, i, count);
            task.Subtasks.Add(new Subtask
            {
                Id = id, TaskId = task.Id, BatchGroupId = group, ShardCount = count, ShardIndex = i, DeviceId = _devices[i],
                Status = i == count - 1 ? SubtaskStatus.Executing : SubtaskStatus.Completed,
                Params = Dataset, ExecutionSpecJson = JsonSerializer.Serialize(spec, Json),
                ResultsJson = i == count - 1 ? null : Output(task.Id, id, report)
            });
        }
        db.Tasks.Add(task);
        await db.SaveChangesAsync();
        return (task.Id, workers);
    }

    private async Task VerifyAsync(int count)
    {
        var (taskId, workers) = await SeedGroupAsync(count);
        var token = CancellationToken.None;
        var round = TrainingShardPlanner.FirstRound(5, 2);
        var initial = await CompleteAsync(taskId, workers[0], null, commit: true);
        Check(initial is (false, 2), "incomplete barrier must not open");
        var wrong = Output(taskId, Guid.NewGuid(), WorkerReport(round, count - 1, count));
        try
        {
            await CompleteAsync(taskId, workers[^1], wrong, commit: true);
            throw new Exception("A checkpoint from another assignment was accepted.");
        }
        catch (InvalidOperationException failure) when (failure.Message.Contains("checkpoint", StringComparison.OrdinalIgnoreCase))
        {
            // Expected rollback.
        }
        var completion = Output(taskId, workers[^1], WorkerReport(round, count - 1, count));
        var rolledBack = await CompleteAsync(taskId, workers[^1], completion, commit: false);
        Check(rolledBack is (true, 3), "rollback precondition");
        var afterRollback = await ReadStepsAsync(taskId);
        Check(afterRollback.Count == count && afterRollback.Single(w => w.Id == workers[^1]).Status == SubtaskStatus.Executing,
            "a failed transaction leaked an aggregate or a completed worker");

        for (var index = 0; index < 3; ++index)
        {
            var release = await CompleteAsync(taskId, workers[^1], completion, commit: true);
            Check(release is (true, 3), "release must use three reads");
            Check(await CompleteAsync(taskId, workers[^1], null, commit: true) is (false, 2), "duplicate worker completion");
            var steps = await ReadStepsAsync(taskId);
            var aggregate = steps.Single(s => s.ShardIndex == -1 && s.Status == SubtaskStatus.Pending);
            Check(aggregate.Preferred == (index == 0 ? _devices[0] : _devices[^1]), "prefer the previous reducer");
            var dto = ToDto(taskId, aggregate);
            var spec = dto.ExecutionSpec!;
            Check(spec.TrainingRound?.Index == index && spec.CheckpointShardUrls.Count == count, "barrier shape");
            Check(spec.TrainingRound!.EpochCount == (index == 2 ? 1 : 2), "last local epoch budget");
            Check(spec.TrainingRound.Workers.Count == count, "all worker reports must reach the aggregator");
            var final = TrainingBarrier.Summarize(round, count, 3, 2, spec.TrainingRound.Workers,
                new string((char)('A' + index), 64), 320);
            var next = await CompleteAsync(taskId, aggregate.Id, Output(taskId, aggregate.Id, final), commit: true);
            Check(next == (index != 2, index == 2 ? 1 : 3), "next workers must be released once");
            Check((await CompleteAsync(taskId, aggregate.Id, null, commit: true)).Released == false,
                "duplicate aggregator completion");

            var all = await ReadStepsAsync(taskId);
            var group = all.Where(s => s.Status == SubtaskStatus.Pending).OrderBy(s => s.ShardIndex).ToArray();
            if (index == 2)
            {
                Check(group.Length == 0 && all.Count == 3 * (count + 1), "final checkpoint should close the job");
                var checkpoint = ToDto(taskId, all.Single(s => s.Id == aggregate.Id)).OutputArtifacts.Single();
                Check(checkpoint.Training?.OptimizerSteps == final.OptimizerSteps, "report must be readable by the requester");
                break;
            }

            Check(group.Length == count && group.Select(s => s.BatchGroupId).Distinct().Count() == 1, "next group size");
            Check(group.All(s => s.Preferred == _devices[s.ShardIndex]), "reuse the prior provider for each shard");
            round = TrainingShardPlanner.NextRound(round, final);
            var expectedUrl = ArtifactReference.Create(taskId, aggregate.Id, TaskUploadFileType.CheckpointShard, "aggregate", "ckpt");
            var first = ToDto(taskId, group[0]);
            Check(first.ExecutionSpec?.CheckpointUrl == expectedUrl && first.ExecutionSpec.TrainingRound?.ExpectedSourceSha256 == final.CheckpointSha256,
                "the next round must start with the committed global checkpoint");
            Check(group.All(s => s.Parameters == Dataset && s.RamBytes == 123456 && s.SafetyFactor == .7m),
                "dataset and scheduling data must be retained");
            workers = group.Select(s => s.Id).ToArray();
            await using var db = new AppDbContext(_options);
            // Simulate all other providers in one row-version-guarded UPDATE. Each result is different.
            var payload = JsonSerializer.Serialize(group.Take(count - 1).Select(worker => new
            {
                WorkerId = worker.Id, Stamp = Convert.ToHexString(worker.RowVersion),
                Payload = Output(taskId, worker.Id, WorkerReport(round, worker.ShardIndex, count))
            }));
            var results = db.Database.SqlQuery<SyntheticResult>($"""
                SELECT [WorkerId], CONVERT(binary(8), [Stamp], 2) AS [Version], [Payload]
                FROM OPENJSON({payload}) WITH ([WorkerId] uniqueidentifier, [Stamp] varchar(16), [Payload] nvarchar(max))
                """);
            var updated = await db.Subtasks
                .Where(job => job.TaskId == taskId && job.Status == SubtaskStatus.Pending)
                .Join(results, job => job.Id, row => row.WorkerId, (job, row) => new { job, row })
                .Where(x => x.job.RowVersion == x.row.Version)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.job.Status, SubtaskStatus.Completed)
                    .SetProperty(x => x.job.DeviceId, x => x.job.PreferredDeviceId)
                    .SetProperty(x => x.job.ResultsJson, x => x.row.Payload), token);
            Check(updated == count - 1, "all synthetic peers must update once");
            completion = Output(taskId, workers[^1], WorkerReport(round, count - 1, count));
        }

        Console.WriteLine($"PASS SQL Server {count} workers, 3 barriers, epochs 2 + 2 + 1, reads pending 2 / ready 3 / release 3 / final 1");
    }

    private async Task VerifyConcurrencyAsync()
    {
        var (taskId, workers) = await SeedGroupAsync(2);
        var output = Output(taskId, workers[1], WorkerReport(TrainingShardPlanner.FirstRound(5, 2), 1, 2));
        var results = await Task.WhenAll(CompleteAsync(taskId, workers[1], output, true),
            CompleteAsync(taskId, workers[1], output, true));
        Check(results.Count(r => r.Released) == 1 && (await ReadStepsAsync(taskId)).Count == 3, "concurrent completion replay");
        Console.WriteLine("PASS SQL Server concurrent duplicate completion creates exactly one aggregator");
    }

    private async Task<(bool Released, int Reads)> CompleteAsync(Guid taskId, Guid id, string? output, bool commit)
    {
        await using var db = new AppDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        // Same per-task write lock as the dispatcher before a worker status is changed.
        var parent = await db.Tasks.Where(t => t.Id == taskId && t.Type == TaskType.Train && t.Status == TaskStatus.InProgress)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.LastProgressAtUtc, DateTime.UtcNow));
        Check(parent == 1, "training parent is no longer active");
        if (output is not null)
        {
            var actualReducer = _devices[^1];
            var written = await db.Subtasks.Where(s => s.TaskId == taskId && s.Id == id && s.Status != SubtaskStatus.Completed)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.DeviceId, s => s.ShardIndex == -1 ? actualReducer : s.PreferredDeviceId ?? s.DeviceId)
                    .SetProperty(s => s.Status, SubtaskStatus.Completed).SetProperty(s => s.ResultsJson, output));
            Check(written is 0 or 1, "duplicate assignment id");
        }

        var before = _recorder.SelectCount;
        var released = await new DistributedTrainingService(db).CreateAggregatorIfReadyAsync(id, CancellationToken.None);
        var reads = _recorder.SelectCount - before;
        if (commit) await transaction.CommitAsync();
        else await transaction.RollbackAsync();
        return (released, reads);
    }

    private static SubtaskDto ToDto(Guid taskId, Step step) =>
        SubtaskMapping.CreateDto(new Subtask
        {
            Id = step.Id, TaskId = taskId, Task = new TaskEntity { Type = TaskType.Train, Id = taskId },
            ExecutionSpecJson = step.Spec, ResultsJson = step.Results
        }, isRequestorView: true);

    private static TrainingCheckpointReportDto WorkerReport(TrainingRoundDto round, int index, int count)
    {
        var total = count * 5 + 1;
        var (_, samples) = TrainingShardPlanner.ComputeRange(total, index, count);
        var (batches, steps) = TrainingShardPlanner.ComputeSteps(samples, round.EpochCount, 3, 2);
        return new TrainingCheckpointReportDto
        {
            RoundIndex = round.Index, ShardIndex = index, SampleCount = samples, TotalSampleCount = total,
            Encoding = TrainingCheckpointEncoding.TrainableParameters,
            BatchCount = batches, OptimizerSteps = steps, MeanLoss = index + 1,
            CheckpointBytes = 300, CheckpointSha256 = new string('4', 64),
            GraphSha256 = new string('1', 64), WorkloadSha256 = new string('2', 64),
            SourceSha256 = round.ExpectedSourceSha256 ?? new string('3', 64)
        };
    }

    private static string Output(Guid taskId, Guid id, TrainingCheckpointReportDto training)
    {
        var name = training.ShardIndex == -1 ? "aggregate" : $"worker-{training.ShardIndex}";
        var fileUrl = ArtifactReference.Create(taskId, id, TaskUploadFileType.CheckpointShard, name, "ckpt");
        return JsonSerializer.Serialize(new
        {
            subtaskId = id,
            outputs = new[] { new { tensorName = "updated_weights", fileUrl, format = "ckpt", payloadType = "Binary", training } }
        }, Json);
    }

    private sealed record SyntheticResult(Guid WorkerId, byte[] Version, string Payload);
    private sealed record Step(Guid Id, Guid? BatchGroupId, int ShardIndex, SubtaskStatus Status,
        string Spec, string? Results, string Parameters, long RamBytes, decimal SafetyFactor, byte[] RowVersion, Guid? Preferred);

    private static readonly Func<AppDbContext, Guid, IAsyncEnumerable<Step>> Readback =
        EF.CompileAsyncQuery((AppDbContext context, Guid taskId) =>
            context.Subtasks.Where(s => s.TaskId == taskId).OrderBy(s => s.Id)
                .Take(1024)
                .Select(s => new Step(s.Id, s.BatchGroupId, s.ShardIndex, s.Status,
                    s.ExecutionSpecJson, s.ResultsJson, s.Params, s.RequiredRamBytes, s.ResourceSafetyFactor, s.RowVersion, s.PreferredDeviceId)));

    private async Task<List<Step>> ReadStepsAsync(Guid taskId)
    {
        await using var db = new AppDbContext(_options);
        var steps = new List<Step>();
        await foreach (var row in Readback(db, taskId)) steps.Add(row);
        return steps;
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }
}
