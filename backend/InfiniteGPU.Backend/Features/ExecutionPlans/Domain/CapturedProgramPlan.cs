using System.Text.Json;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Training.Domain;
using InfiniteGPU.Contracts.Models;
using TaskEntity = InfiniteGPU.Backend.Data.Entities.Task;
using GraphParameters = InfiniteGPU.Backend.Features.Tasks.Commands.CreateTaskCommand.InferenceParameters;

namespace InfiniteGPU.Backend.Features.ExecutionPlans.Domain;

/// <summary>One immutable forward/backward program and one synchronized update per execution plan.</summary>
internal sealed record CapturedProgramPlan(
    CapturedSgdDto CapturedSgd,
    PartitioningOptionsDto Partitioning,
    SubtaskDto.ExecutionSpecDto.TrainConfigDto TrainConfig,
    TrainingRoundDto TrainingRound,
    string CheckpointUrl,
    string OptimizerModelUrl)
{
    internal const string Marker = "\"capturedSgd\":{";
    public string RunMode => "compile";
    public string OnnxModelUrl => CapturedSgd.ProgramUrl;
    public string ExpectedModelSha256 => CapturedSgd.ProgramSha256;
    public int TrainingProtocol => HardwareCapabilitiesDto.CaptureProtocol;
    public OnnxCompilationDto? Compilation { get; init; }
    public string[]? CompiledInputSlices { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int ContributionBytes => Compilation?.MaxGradientContributionBytes ?? 0;

    internal static CapturedProgramPlan Read(string json) =>
        JsonSerializer.Deserialize<CapturedProgramPlan>(json, PlanGraph.Json) is
            { CapturedSgd: not null, TrainConfig: not null, TrainingRound: not null, Partitioning.Enabled: true } plan
            ? plan : throw new InvalidOperationException("Missing training compiler contract.");

    internal static Subtask Start(TaskEntity task, CreateTaskCommand request, DateTime now,
        InferenceOptions? limits = null)
    {
        if (request.Training is not { CapturedSgd: { } program } training ||
            request.Partitioning is not { Enabled: true } partition || request.InitialSubtaskId is not { } id ||
            request.CheckpointUrl == null || request.OptimizerModelUrl == null)
            throw new ArgumentException("Missing training program sources.");

        limits ??= new();
        int batches = partition.MicroBatchCount;
        if (batches < 1 || batches > limits.MaxMicroBatches || batches > training.SampleCount ||
            limits.MaxStageRuns / batches < (partition.RequestedStageCount == 1 ? 1 : 2))
            throw new ArgumentException("Invalid training microbatch count.");
        long transfer = 0;
        if (program.Weights is { } pinned)
        {
            transfer = OnnxCompilerAdmission.PinnedTransferLimit(pinned, limits);
            // WeightBytes sizes complete files, including unreferenced tensors.
            // CompileSource and PlanGraph enforce the total limit on the actual
            // stage ranges even when no worker can reuse an earlier download.
            transfer = Math.Min(transfer, ((long)limits.MaxExternalModelGiB << 30) / batches);
        }
        // The native checkpoint bounds the trainable FP32 vector. Add the loss
        // and both wire headers. The compiler checks the exact graph outputs.
        OnnxCompilationDto? compilation = batches > 1 || program.Weights != null
            ? new((long)limits.MaxModelMiB << 20, Math.Min(limits.MaxStages, limits.MaxStageRuns / batches),
                program.Weights, transfer)
            {
                MaxGradientContributionBytes = batches == 1 ? null : checked((int)Math.Min((long)limits.MaxInputMiB << 20,
                    SgdMicroBatchDto.WireBytes(program.CheckpointBytes + sizeof(float))))
            }
            : null;
        var initial = TrainingShardPlanner.FirstRound(training.Epochs, 1, "synchronous-sgd", 0, request.TaskId) with
        {
            ExpectedSamples = training.SampleCount, ExpectedSourceSha256 = program.CheckpointSha256,
            BaseCheckpoint = new(request.CheckpointUrl, program.CheckpointSha256, program.CheckpointBytes)
        };
        var spec = new CapturedProgramPlan(program, partition, new()
        {
            Epochs = training.Epochs, BatchSize = 0, GradientAccumulationSteps = 1, LearningRate = training.LearningRate
        }, initial, request.CheckpointUrl, request.OptimizerModelUrl)
        {
            Compilation = compilation
        };
        var data = new GraphParameters
        {
            Bindings = training.Inputs.Select(x => Bind(x.TensorName, x.FileUrl))
                .Concat(training.Outputs.Select(x => Bind(x.TensorName, x.FileUrl))).ToArray(),
            Outputs = program.Gradients.Prepend(program.Loss)
                .Select(name => new GraphParameters.OutputBinding(name, InferencePayloadType.Binary, "igt")).ToArray()
        };
        return spec.Compiler(id, task.Id, JsonSerializer.Serialize(new { inference = data }, PlanGraph.Json),
            task.RequiredRamBytes, task.RequiredDiskBytes, task.RequiredComputeTops, task.RequiredNetworkMbps,
            task.ResourceSafetyFactor, now);

        static GraphParameters.InferenceBinding Bind(string name, string? uri) => new(name, InferencePayloadType.Binary, null, uri);
    }

    private Subtask Compiler(Guid id, Guid task, string parameters, long ram, long disk,
        double tops, double mbps, decimal safety, DateTime now)
    {
        TrainingShardPlanner.ValidateRound(TrainingRound);
        return new Subtask
        {
            Id = id, TaskId = task, ShardCount = 1, ShardIndex = 0,
            Params = parameters, OnnxModelBlobUri = OnnxModelUrl,
            ExecutionSpecJson = JsonSerializer.Serialize(this, PlanGraph.Json),
            RequiredRamBytes = ram, RequiredDiskBytes = disk, RequiredComputeTops = tops,
            RequiredNetworkMbps = mbps, ResourceSafetyFactor = safety, CreatedAt = now
        };
    }

    internal CapturedProgramPlan BindWorkload(ExecutionPlanSubmissionDto plan)
    {
        var round = TrainingRound;
        if (round.TaskId != plan.TaskId || plan.MicroBatchCount != Partitioning.MicroBatchCount ||
            plan.MicroBatchCount > round.ExpectedSamples || plan.Stages.Count < 1 ||
            plan.Stages.Count == 1 && (plan.MicroBatchCount == 1 || Partitioning.RequestedStageCount != 1 ||
                CapturedSgd.TensorParallel) ||
            plan.MicroBatchCount > 1 && (ContributionBytes <= SgdMicroBatchDto.HeaderBytes ||
                !plan.Stages.Single(s => s.IsTerminal).OutputNames.SequenceEqual(CapturedSgd.Gradients.Prepend(CapturedSgd.Loss))) ||
            !ExpectedModelSha256.Equals(plan.SourceModelSha256, StringComparison.OrdinalIgnoreCase) ||
            !PlanGraph.IsDigest(plan.TrainingWorkloadSha256) || plan.TrainingSamples is not > 0 ||
            plan.TrainingSamples != round.ExpectedSamples || (round.ExpectedWorkloadSha256 != null &&
                round.ExpectedWorkloadSha256 != plan.TrainingWorkloadSha256))
            throw new ArgumentException("The compiled stages do not match the selected training program or dataset.");
        var slices = plan.SliceInputNames?.Order(StringComparer.Ordinal).ToArray();
        if (round.ExpectedWorkloadSha256 != null &&
            !(slices ?? []).SequenceEqual(CompiledInputSlices ?? [], StringComparer.Ordinal))
            throw new ArgumentException("The training sample axes changed between rounds.");
        return this with
        {
            CompiledInputSlices = slices,
            TrainingRound = round with { ExpectedWorkloadSha256 = plan.TrainingWorkloadSha256 }
        };
    }

    internal static CheckpointArtifact VerifiedUpdate(Guid task, Guid terminal, TrainingRoundDto round,
        CapturedSgdDto program, TrainingResult? result)
    {
        if (round.TaskId != task || round.ExpectedWorkloadSha256 == null ||
            result?.Outputs is not [{ TensorName: "updated_weights", Format: "ckpt", Training: { } report } checkpoint] ||
            !ArtifactReference.IsFor(checkpoint.FileUrl, task, terminal, TaskUploadFileType.CheckpointShard, "aggregate", "ckpt") ||
            !PlanGraph.IsDigest(report.GraphSha256) ||
            !string.Equals(report.GraphSha256, program.GraphSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The update does not match the training program.");
        TrainingBarrier.ValidateStep(round, report);
        return checkpoint;
    }

    internal Subtask? Advance(PlanContext plan, Guid terminal, DateTime now)
    {
        var update = VerifiedUpdate(plan.TaskId, terminal, TrainingRound, CapturedSgd,
            JsonSerializer.Deserialize<TrainingResult>(plan.Result ?? "{}", PlanGraph.Json));
        if (TrainingRound.IsFinal) return null;
        var next = this with
        {
            TrainingRound = TrainingShardPlanner.NextRound(TrainingRound, update.Training),
            CheckpointUrl = update.FileUrl
        };
        return next.Compiler(Guid.NewGuid(), plan.TaskId, plan.Parameters, plan.Ram, plan.Disk,
            plan.Tops, plan.Mbps, plan.Safety, now);
    }
}
