using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Backend.Features.Training.Domain;

internal sealed record TrainingResources(
    long RamBytes,
    long DiskBytes,
    long VideoMemoryBytes,
    double ComputeTops,
    double NetworkMbps,
    bool RequiresGpu,
    bool RequiresNpu,
    decimal SafetyFactor);

internal sealed record TrainingCompletion(
    Guid Id,
    Guid TaskId,
    Guid? BatchGroupId,
    int ShardIndex,
    int ShardCount,
    string ExecutionSpecJson,
    string? ResultsJson,
    TrainingResources Resources);

internal sealed record TrainingWorkerResult(Guid Id, int ShardIndex, string? ResultsJson, Guid? DeviceId,
    Guid? PreviousAggregatorDevice);

internal sealed record TrainingPlacement(int ShardIndex, Guid? DeviceId, string? Dataset);

internal sealed record CheckpointArtifact(
    string TensorName, string FileUrl, string Format, TrainingCheckpointReportDto Training);

internal sealed record TrainingResult(IReadOnlyList<CheckpointArtifact>? Outputs);

internal sealed record TrainingExecutionSpec
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public required string RunMode { get; init; }
    public required string OnnxModelUrl { get; init; }
    public required string OptimizerModelUrl { get; init; }
    public required string CheckpointUrl { get; init; }
    public string? EvalModelUrl { get; init; }
    public string? ExpectedModelSha256 { get; init; }
    public required SubtaskDto.ExecutionSpecDto.TrainConfigDto TrainConfig { get; init; }
    public SubtaskDto.ExecutionSpecDto.ShardDescriptorDto? Shard { get; init; }
    public required TrainingRoundDto TrainingRound { get; init; }
    public string[] CheckpointShardUrls { get; init; } = [];

    [JsonIgnore] public int BatchSize => TrainConfig.BatchSize ?? 0;
    [JsonIgnore] public int Accumulation => TrainConfig.GradientAccumulationSteps ?? 1;

    internal static decimal? WorkerEffort(JsonElement definition, JsonElement outputs, int index, int count)
    {
        if (definition.Deserialize<TrainingExecutionSpec>(JsonOptions) is not
                { RunMode: "training", TrainConfig: not null, TrainingRound: { } round } spec ||
            outputs.GetArrayLength() != 1 || outputs[0].Deserialize<CheckpointArtifact>(JsonOptions) is not
                { TensorName: "updated_weights", Format: "ckpt", Training: { } report })
            return null;
        try
        {
            // Validate the assigned range, epochs, batch and optimizer counts before metering.
            // The barrier verifies the same dataset size and digest across workers before settlement.
            TrainingBarrier.ValidateWorker(round, index, count, spec.BatchSize, spec.Accumulation, report);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or OverflowException)
        {
            return null;
        }

        // Keep one full round worth one unit to stay compatible with previously accepted 1 / count
        // meters. A short last round, partial global batch or uneven split earns its actual fraction.
        int samples = round.GlobalBatchSize is > 0
            ? Math.Min(round.GlobalBatchSize.Value, report.TotalSampleCount)
            : report.TotalSampleCount;
        int epochs = Math.Min(round.LocalEpochs, round.TotalEpochs);
        return (decimal)report.SampleCount * round.EpochCount / ((decimal)samples * epochs);
    }

    public static TrainingExecutionSpec Parse(TrainingCompletion current)
    {
        var spec = Parse<TrainingExecutionSpec>(current.ExecutionSpecJson);
        var distributed = spec.TrainConfig?.Distributed;
        if (current.BatchGroupId is null || distributed is not { Enabled: true } ||
            spec.TrainingRound is null || spec.TrainingRound.TotalEpochs != spec.TrainConfig!.Epochs ||
            spec.TrainingRound.TaskId is { } id && current.TaskId != id ||
            spec.TrainingRound.LocalEpochs != distributed.LocalEpochs ||
            current.ShardCount != TrainingShardPlanner.ActiveWorkers(spec.TrainingRound, distributed.WorkerCount) ||
            !string.Equals(distributed.AggregationStrategy, spec.TrainingRound.IsSynchronous
                ? TrainingShardPlanner.SynchronousSgd : TrainingShardPlanner.LocalSgd, StringComparison.OrdinalIgnoreCase) ||
            spec.TrainingRound.IsSynchronous && (spec.BatchSize != spec.TrainingRound.GlobalBatchSize ||
                spec.Accumulation != 1 || spec.TrainConfig.LearningRate is not > 0) ||
            spec.BatchSize < 0 || spec.Accumulation < 1 ||
            string.IsNullOrWhiteSpace(spec.OnnxModelUrl) || string.IsNullOrWhiteSpace(spec.OptimizerModelUrl) ||
            string.IsNullOrWhiteSpace(spec.CheckpointUrl))
            throw new InvalidOperationException("Invalid distributed training configuration.");

        TrainingShardPlanner.ValidateRound(spec.TrainingRound);
        var valid = current.ShardIndex switch
        {
            -1 => spec.RunMode == "training-aggregate" && spec.TrainingRound.Workers.Count == current.ShardCount &&
                  spec.CheckpointShardUrls.Length == current.ShardCount,
            >= 0 => spec.RunMode == "training" && spec.Shard?.Index == current.ShardIndex &&
                    spec.Shard.Count == current.ShardCount && spec.TrainingRound.Workers.Count == 0,
            _ => false
        };
        return valid ? spec : throw new InvalidOperationException("Unexpected training role or worker count.");
    }

    public CheckpointArtifact ReadOutput(Guid taskId, Guid subtaskId, int index, int count, string? results)
    {
        var result = Parse<TrainingResult>(results);
        var name = index == -1 ? "aggregate" : $"worker-{index}";
        if (result.Outputs is not [{ TensorName: "updated_weights", Format: "ckpt", Training: not null } output] ||
            !ArtifactReference.IsFor(output.FileUrl, taskId, subtaskId, TaskUploadFileType.CheckpointShard, name, "ckpt"))
            throw new InvalidOperationException("Expected a single checkpoint produced by this training assignment.");

        if (index == -1)
            TrainingBarrier.ValidateAggregate(TrainingRound, count, BatchSize, Accumulation, output.Training);
        else
            TrainingBarrier.ValidateWorker(TrainingRound, index, count, BatchSize, Accumulation, output.Training);
        return output;
    }

    public TrainingExecutionSpec ForAggregation(Guid taskId, int count, IReadOnlyList<TrainingWorkerResult> workers)
    {
        if (workers.Count != count)
            throw new InvalidOperationException("Training barrier is missing workers.");

        var reports = new TrainingCheckpointReportDto[count];
        var urls = new string[count];
        for (var i = 0; i < count; ++i)
        {
            var worker = workers[i];
            if (worker.ShardIndex != i)
                throw new InvalidOperationException("Training barrier contains a duplicate or missing shard.");
            var output = ReadOutput(taskId, worker.Id, i, count, worker.ResultsJson);
            reports[i] = output.Training;
            urls[i] = output.FileUrl;
        }

        // Verify the whole cohort before committing a billable aggregation job.
        TrainingBarrier.ValidateCohort(TrainingRound, count, BatchSize, Accumulation, reports);
        var basis = TrainingRound.BaseCheckpoint;
        if (TrainingRound.TaskId == taskId && TrainingRound.Index == 0 && reports[0].ReusableBaseBytes > 0)
            basis = new TrainingBaseCheckpoint(CheckpointUrl, reports[0].SourceSha256, reports[0].ReusableBaseBytes);
        return this with
        {
            RunMode = "training-aggregate",
            Shard = null,
            TrainingRound = TrainingRound with { Workers = reports, ExpectedSamples = reports[0].TotalSampleCount, BaseCheckpoint = basis },
            CheckpointShardUrls = urls
        };
    }

    public TrainingExecutionSpec ForWorker(TrainingRoundDto nextRound, string checkpointUrl, int index, int count)
    {
        return this with
        {
            RunMode = "training",
            Shard = new SubtaskDto.ExecutionSpecDto.ShardDescriptorDto
            {
                Index = index,
                Count = count,
                Fraction = (decimal)TrainingShardPlanner.ComputeRange(nextRound, nextRound.ExpectedSamples!.Value, index, count).Count
                    / TrainingShardPlanner.ComputeWindow(nextRound, nextRound.ExpectedSamples.Value).Count
            },
            TrainingRound = nextRound,
            CheckpointUrl = checkpointUrl,
            CheckpointShardUrls = []
        };
    }

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    private static T Parse<T>(string? json) where T : class
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(json) && JsonSerializer.Deserialize<T>(json, JsonOptions) is { } value)
                return value;
        }
        catch (JsonException)
        {
            // Parsing failures are expected for untrusted provider output. Never include a payload in a log.
        }
        throw new InvalidOperationException("Malformed training execution data.");
    }
}
