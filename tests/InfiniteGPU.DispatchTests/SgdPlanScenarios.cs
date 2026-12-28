using System.Text.Json;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Validators;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<Subtask?>> PendingSgd =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken ct) => db.Subtasks.AsNoTracking()
            .Where(s => s.TaskId == id && s.Status == SubtaskStatus.Pending)
            .OrderBy(s => s.ExecutionStage!.Index).ThenByDescending(s => s.ShardIndex).ThenBy(s => s.Id).FirstOrDefault());

    internal async Task SgdPlanAsync()
    {
        StageCapacityDto[] offers =
        [
            new(8 * GiB, GiB) { OptimizerMemoryBytes = 6 * GiB, OptimizerDiskBytes = 0 },
            new(6 * GiB, 8 * GiB) { OptimizerMemoryBytes = 0, OptimizerDiskBytes = 7 * GiB },
            new(4 * GiB, 3 * GiB) { OptimizerMemoryBytes = 2 * GiB, OptimizerDiskBytes = 2 * GiB }
        ];
        Require(DispatchStore.CapacityWindow(offers, 2).SequenceEqual([offers[0], offers[2]]));
        Require(DispatchStore.CapacityWindow(offers, 1).Single() == offers[2]);
        await SeedAsync();
        await using var db = database.Open();
        var plans = new ExecutionPlanService(db, database.Clock);
        var service = database.Service(db, plans: plans);
        var hardware = Hardware();
        var primary = await ConnectAsync(db, "sgd-compiler", Provider, hardware);
        var other = await ConnectAsync(db, "sgd-runner", Other, hardware);
        var inferenceOnly = await ConnectAsync(db, "sgd-inferenceOnly", Other, InferenceOnly());
        foreach (var pc in new[] { primary, other, inferenceOnly }) LiveWorkers.Register(pc);
        try
        {
            const int rows = 13;
            foreach (var (tensor, batches, width, pinned) in new[]
            {
                (false, 1, 2, false), (true, 1, 2, false),
                (false, 3, 2, false), (true, 3, 2, true), (false, 3, 1, true),
                (false, 9, 1, true), (true, 9, 2, true)
            })
            {
                var job = Jobs(type: TaskType.Train);
                job.RequiredDiskBytes = GiB;
                job.Subtasks.Clear();
                var inputId = Guid.NewGuid();
                var limits = new InferenceOptions { MaxExternalModelGiB = 1 };
                string Source(string slot, string extension = "onnx") => ArtifactReference.Create(job.Id, inputId,
                    TaskUploadFileType.Model, slot, extension);
                var captured = new CapturedSgdDto(Source("manifest", "json"), new string('b', 64),
                    Source("program"), new string('a', 64), Source("model"), tensor)
                {
                    Loss = "loss", Gradients = ["gradient0"], GraphSha256 = new string('c', 64),
                    CheckpointSha256 = new string('e', 64), CheckpointBytes = 256,
                    Weights = pinned ? new OnnxPackageDto("test/weights", new string('e', 40),
                        $"capture-{new string('a', 64)}.onnx", 4096, new string('a', 64), 512L << 20) { Captured = true } : null
                };
                var training = new CreateTaskCommand.TrainingParameters
                {
                    CapturedSgd = captured, SampleCount = rows, Epochs = 2, LearningRate = .01m,
                    Inputs = [new("input", InferencePayloadType.Binary, ArtifactReference.Create(job.Id,
                        inputId, TaskUploadFileType.Input, "input", "npy")),
                        new("gain", InferencePayloadType.Binary, ArtifactReference.Create(job.Id,
                            inputId, TaskUploadFileType.Input, "gain", "npy"))]
                };
                var command = new CreateTaskCommand(Requester, job.Id, "sgd", Source("model"), Source("optimizer"),
                    Source("checkpoint", "ckpt"), null, TaskType.Train, false, inputId, null, training,
                    null, new() { Enabled = true, RequestedStageCount = width, MicroBatchCount = batches });
                var validator = new CreateTaskCommandValidator(Options.Create(limits));
                Require(validator.Validate(command).IsValid);
                foreach (var bad in new[]
                {
                    command with { Partitioning = null },
                    command with { Partitioning = new() { Enabled = true, RequestedStageCount = 1 } },
                    command with { Partitioning = new() { Enabled = true, RequestedStageCount = 2, MicroBatchCount = rows + 1 } },
                    command with { Training = training with { BatchSize = 1 } },
                    command with { Training = training with { CapturedSgd = captured with { ManifestUrl = captured.ProgramUrl } } },
                    command with { Training = training with { CapturedSgd = captured with { Gradients = ["loss"] } } },
                    command with { Training = training with { CapturedSgd = captured with { CheckpointSha256 = "stale" } } },
                    command with { Training = training with { CapturedSgd = null } }
                }) Require(!validator.Validate(bad).IsValid);

                if (pinned)
                {
                    Require(!new CreateTaskCommandValidator().Validate(command).IsValid);
                    var changed = captured with { Weights = captured.Weights! with { Digest = new string('0', 64) } };
                    Require(!validator.Validate(command with { Training = training with { CapturedSgd = changed } }).IsValid);
                }
                job.Subtasks.Add(CapturedProgramPlan.Start(job, command, Now, limits));
                db.Tasks.Add(job);
                await SaveAsync(db);
                string source = captured.CheckpointSha256;
                for (int round = 0; round < 2; round++)
                {
                    var compiler = Present(await PendingSgd(db, job.Id, _ct));
                    Require(await service.AcceptSubtaskAsync(compiler.Id, Other, inferenceOnly.Id, _ct) == null);
                    var spec = CapturedProgramPlan.Read(compiler.ExecutionSpecJson);
                    Require(spec.Compilation?.Package == captured.Weights);
                    Require(spec.TrainingRound.Index == round && spec.TrainingRound.ExpectedSourceSha256 == source);
                    var lease = await AcceptAsync(service, compiler, primary);
                    var workload = new string('d', 64);
                    int count = tensor ? 2 : width - 1;
                    ExecutionPlanSubmissionDto Submit(WorkerLease grant, string data, int samples = rows,
                        int? overrideCount = null, long size = 1024, string? sliced = null)
                    {
                        int branches = overrideCount ?? count;
                        var parents = Enumerable.Range(0, branches).ToArray();
                        return new()
                        {
                            TaskId = job.Id, CompilerSubtaskId = compiler.Id, LeaseId = grant.LeaseId,
                            MicroBatchCount = batches, SliceInputNames = batches > 1 ? [sliced ?? "input"] : null,
                            TrainingSamples = samples, TrainingWorkloadSha256 = data, SourceModelSha256 = captured.ProgramSha256,
                            Stages = Enumerable.Range(0, branches + 1).Select(i => new ExecutionStageSubmissionDto
                            {
                                Index = i, TopologyLevel = i == branches && branches > 0 ? 1 : 0, IsTerminal = i == branches,
                                PredecessorIndices = i == branches ? parents : [],
                                EstimatedPeakMemoryBytes = GiB, ModelSizeBytes = size, ModelSha256 = new string('9', 64),
                                ModelBlobUri = ArtifactReference.Create(job.Id, compiler.Id,
                                    TaskUploadFileType.PlanStage, $"stage-{i}", "onnx"),
                                InputNames = i == branches && branches > 0
                                    ? parents.Select(p => $"hidden{p}").ToArray() : ["input", "gain"],
                                OutputNames = i == branches ? ["loss", "gradient0"] : [$"hidden{i}"]
                            }).ToArray()
                        };
                    }
                    if (tensor) await ThrowsAsync<ArgumentException>(() =>
                        plans.SubmitAsync(Provider, Submit(lease, workload, overrideCount: 1), _ct));
                    if (pinned)
                    {
                        long perBatch = GiB / batches;
                        Require(spec.Compilation!.MaxTransferBytes == perBatch);
                        await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Provider,
                            Submit(lease, workload, size: perBatch / (count + 1) + 1), _ct));
                    }
                    await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Provider, Submit(lease, workload, 6), _ct));
                    await plans.SubmitAsync(Provider, Submit(lease, workload), _ct);
                    if (round == 0)
                    {
                        Advance(5);
                        var stale = lease;
                        Require(await service.FailSubtaskAsync(lease, _ct) is { WasReassigned: true });
                        lease = await AcceptAsync(service, compiler, other);
                        await ThrowsAsync<ArgumentException>(() => plans.SubmitAsync(Other, Submit(lease, new string('8', 64)), _ct));
                        if (batches > 1) await ThrowsAsync<ArgumentException>(() =>
                            plans.SubmitAsync(Other, Submit(lease, workload, sliced: "gain"), _ct));
                        await plans.SubmitAsync(Other, Submit(lease, workload), _ct);
                        await ThrowsAsync<UnauthorizedAccessException>(() => plans.SubmitAsync(Provider, Submit(stale, workload), _ct));
                    }
                    Advance(10);
                    if (tensor && round == 0 && batches == 1)
                    {
                        foreach (var invalid in new[]
                        {
                            new ExecutionMetricsDto { Device = "compiler-cpu", DurationSeconds = 1, InputUnits = 1 },
                            new ExecutionMetricsDto { Device = "cpu", DurationSeconds = 1, OutputUnits = 1 },
                            new ExecutionMetricsDto { Device = "compiler-cpu", DurationSeconds = 1, AcceleratorBytes = 1 },
                            new ExecutionMetricsDto { Device = "compiler-cpu", DurationSeconds = 1, SharedMemory = true },
                            new ExecutionMetricsDto { Device = "gpu", DurationSeconds = 1 },
                            new ExecutionMetricsDto { Device = "npu", DurationSeconds = 1 }
                        })
                            Require(await service.CompleteSubtaskAsync(lease, new SubmitResultDto
                            {
                                SubtaskId = lease.SubtaskId, LeaseId = lease.LeaseId,
                                CompletedAtUtc = database.Clock.GetUtcNow(), Metrics = invalid, Outputs = Array.Empty<object>()
                            }, _ct) == null);
                        Console.WriteLine("PASS ONNX compiler rejects token, accelerator and shared memory counters before settlement.");
                    }
                    Require(await service.CompleteSubtaskAsync(lease, Result(lease, device: "compiler-cpu",
                        outputs: Array.Empty<object>()), _ct) is { TaskCompleted: false });
                    var contributions = new Guid[batches - 1];
                    for (int step = 0; step < (count + 1) * batches - 1; step++)
                    {
                        var first = Present(await PendingSgd(db, job.Id, _ct));
                        Require(await service.AcceptSubtaskAsync(first.Id, Other, inferenceOnly.Id, _ct) == null);
                        var root = Present(await service.AcceptSubtaskAsync(first.Id, Provider, primary.Id, _ct));
                        var execution = Present(SubtaskMapping.CreateDto(root.Subtask).ExecutionSpec);
                        Require(execution is { RunMode: "training-stage", CapturedSgd: null, CheckpointUrl: null });
                        Require(execution.Compilation?.Package == captured.Weights);
                        Require(execution.Shard?.Count == batches && execution.Shard.Index == first.ShardIndex);
                        var rank = first.ShardIndex;
                        var rootLease = Lease(root);
                        bool partial = execution.SgdBatch != null;
                        if (partial)
                        {
                            Require(execution.SgdBatch is { Samples: rows, Prior.Length: 0 } batch && batch.PlanId == compiler.Id);
                            Require(rank < batches - 1 && contributions[rank] == Guid.Empty);
                            contributions[rank] = first.Id;
                        }
                        bool slice = batches > 1 && (!partial || count == 0);
                        Require(execution.SliceInputs == slice && (!slice || execution.SliceInputNames.SequenceEqual(["input"])));
                        Advance(2);
                        string name = partial ? SgdMicroBatchDto.Output : execution.Partition!.OutputNames.Single();
                        var artifact = ArtifactReference.Create(job.Id, first.Id, TaskUploadFileType.Output, name, "igt");
                        SubmitResultDto Progress(WorkerLease grant, string? checksum = null) => Result(grant, duration: 2, outputs: new[]
                        {
                            new { tensorName = name, payloadType = "Binary", fileUrl = artifact, format = "igt",
                                sha256 = checksum ?? new string('6', 64) }
                        });
                        if (partial && round == 0 && rank == 0)
                        {
                            var stale = rootLease;
                            Require(await service.CompleteSubtaskAsync(stale, Progress(stale, "damaged"), _ct) == null);
                            Require(await service.FailSubtaskAsync(rootLease, _ct) is { WasReassigned: true });
                            rootLease = await AcceptAsync(service, first, other);
                            Require(await service.CompleteSubtaskAsync(stale, Progress(stale), _ct) == null);
                            Advance(2);
                        }
                        var done = Progress(rootLease);
                        Require(await service.CompleteSubtaskAsync(rootLease, done, _ct) is { TaskCompleted: false });
                        if (partial) Require(await service.CompleteSubtaskAsync(rootLease, done, _ct) is { TaskCompleted: false });
                    }
                    var final = Present(await PendingSgd(db, job.Id, _ct));
                    var update = Present(await service.AcceptSubtaskAsync(final.Id, Other, other.Id, _ct));
                    var last = Lease(update);
                    var binding = Present(SubtaskMapping.CreateDto(update.Subtask).ExecutionSpec);
                    WorkerLease? lost = null;
                    Require(binding.Shard?.Index == batches - 1 && binding.Compilation?.Package == captured.Weights);
                    if (batches > 1)
                    {
                        var batch = Present(binding.SgdBatch);
                        Require(batch.Prior.Select(c => c.SubtaskId).SequenceEqual(contributions));
                        Require(batch.Version == SgdMicroBatchDto.Fingerprint(compiler.Id, binding.TrainingRound!,
                            captured.ProgramSha256, binding.ExpectedModelSha256!, batches));
                        if (round == 0)
                        {
                            // All gradients were already delivered when the first
                            // optimizer vanished. Its replacement must inherit the
                            // exact same reduction and checkpoint, with a new lease.
                            lost = last;
                            Advance(2);
                            Require(await service.FailSubtaskAsync(last, _ct) is { WasReassigned: true });
                            var replacement = Present(await service.AcceptSubtaskAsync(final.Id, Provider, primary.Id, _ct));
                            last = Lease(replacement);
                            var next = Present(SubtaskMapping.CreateDto(replacement.Subtask).ExecutionSpec);
                            Require(last.LeaseId != lost.Value.LeaseId && next.CheckpointUrl == binding.CheckpointUrl &&
                                next.ExpectedModelSha256 == binding.ExpectedModelSha256 &&
                                next.SgdBatch is { } retries && retries.Version == batch.Version && retries.Prior.SequenceEqual(batch.Prior));
                            binding = next;
                        }
                    }
                    Require(binding.RunMode == "training-step" && binding.CapturedSgd?.TensorParallel == tensor &&
                        binding.TrainingRound?.ExpectedWorkloadSha256 == workload &&
                        binding.TrainingRound.ExpectedSourceSha256 == source);
                    Advance(10);
                    var report = new TrainingCheckpointReportDto
                    {
                        Encoding = round == 0 ? TrainingCheckpointEncoding.GlobalParameters : TrainingCheckpointEncoding.Complete,
                        RoundIndex = round, ShardIndex = -1, SampleCount = rows, TotalSampleCount = rows,
                        BatchCount = 1, OptimizerSteps = 1,
                        MeanLoss = .5, SourceSha256 = source, GraphSha256 = captured.GraphSha256, WorkloadSha256 = workload,
                        CheckpointSha256 = new string(round == 0 ? '3' : '4', 64), CheckpointBytes = 256, ReusableBaseBytes = 256
                    };
                    SubmitResultDto Finish(TrainingCheckpointReportDto receipt, WorkerLease? owner = null)
                        => Result(owner ?? last, outputs: new[]
                    {
                        new { tensorName = "updated_weights", payloadType = "Binary", format = "ckpt",
                            fileUrl = ArtifactReference.Create(job.Id, final.Id, TaskUploadFileType.CheckpointShard, "aggregate", "ckpt"),
                            training = receipt }
                    });
                    foreach (var stale in new[] { report with { RoundIndex = round + 1 },
                        report with { SourceSha256 = new string('2', 64) },
                        report with { TrainableSha256 = "stale" },
                        report with { GraphSha256 = new string('1', 64) }, report with { WorkloadSha256 = new string('f', 64) } })
                        Require(await service.CompleteSubtaskAsync(last, Finish(stale), _ct) == null);
                    if (lost is { } expired)
                        Require(await service.CompleteSubtaskAsync(expired, Finish(report, expired), _ct) == null);
                    var result = Finish(report);
                    Require((await service.CompleteSubtaskAsync(last, result, _ct))?.TaskCompleted == (round == 1));
                    Require((await service.CompleteSubtaskAsync(last, result, _ct))?.TaskCompleted == (round == 1));
                    var results = new TaskResultQuery(new TaskResultStore(db));
                    database.Sql.Reset();
                    var files = await results.ReadAsync(Requester, job.Id, _ct);
                    var statement = database.Sql.Statements.Single();
                    Require(statement.StartsWith("-- " + ResultsTag, StringComparison.Ordinal) &&
                        !statement.Contains("[Params]") && !statement.Contains("[ExecutionSpecJson]"));
                    if (round == 0) Require(files.Length == 0);
                    else
                    {
                        Require(files is [{ Name: "updated_weights", Format: "ckpt", Bytes: 256 } file] &&
                            file.Sha256 == report.CheckpointSha256 && ArtifactReference.IsFor(file.FileUrl, job.Id,
                                final.Id, TaskUploadFileType.CheckpointShard, "aggregate", "ckpt"));
                        Require((await results.ReadAsync(Other, job.Id, _ct)).Length == 0);
                        await CheckRunCheckpointAsync(db, job.Id, last);
                    }
                    source = report.CheckpointSha256;
                }
                int executions = batches * (tensor ? 3 : width);
                Require(await TestQueries.Count(db, job.Id, SubtaskStatus.Completed, _ct) == 2 * (1 + executions));
                await VerifySgdTopologyAsync(db, job.Id, tensor ? 3 : width, batches);
                Console.WriteLine($"PASS staged SGD tensor={tensor}, batches={batches}, width={width}, pinned={pinned}, " +
                    "two bound rounds, stale workload, graph, lease, parent and duplicate receipts.");
            }
        }
        finally
        {
            foreach (var pc in new[] { primary, other, inferenceOnly }) LiveWorkers.Remove(pc);
        }
    }
}
