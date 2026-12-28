using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Training;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Desktop.Services.Training;

public sealed record TrainingCheckpoint(byte[] Checkpoint, TrainingCheckpointReportDto Report)
{
    public double ComputeSeconds { get; init; }
    public long WorkingBytes { get; init; }
}

internal static class TrainingWorkerClient
{
    internal static Task<TrainingCheckpoint> ApplyStepAsync(byte[] training, byte[] optimizer, byte[] checkpoint,
        byte[] basis, TrainingRoundDto round, decimal rate, string parameterSha256, double loss,
        IReadOnlyList<(string Name, long[] Dimensions, float[] Values)> gradients,
        Func<int, CancellationToken, Task>? progress, CancellationToken token, TrainingWorkerPool? pool = null)
    {
        token.ThrowIfCancellationRequested();
        TrainingShardPlanner.ValidateRound(round);
        if (round is not { IsSynchronous: true, ExpectedSamples: > 0, ExpectedSourceSha256: not null,
            ExpectedWorkloadSha256: not null, BaseCheckpoint: not null, Workers.Count: 0 } ||
            rate <= 0 || !double.IsFinite(loss) || !TrainingShardPlanner.IsDigest(parameterSha256) ||
            gradients.Count is < 1 or > 4096)
            throw new InvalidDataException("Invalid partitioned SGD assignment.");

        var payload = new TrainingInputs(training, optimizer, pool);
        string source = payload.SetSource(checkpoint, round.ExpectedSourceSha256, [], round,
            (_, _) => Task.FromResult(basis));
        int elements = gradients.Sum(g => g.Values.Length);
        payload.AddGradients(gradients.Select(g => (ReadOnlyMemory<float>)g.Values).ToArray(), elements);
        var parameters = gradients.Select(g => new TrainingTensor(g.Name, 1, g.Dimensions)).ToArray();
        var job = new TrainingJob(round, 0, 1, round.ExpectedSamples.Value, round.GlobalBatchSize!.Value, 1, rate,
            source, payload.GraphSha256, round.ExpectedWorkloadSha256, [new TrainingTensor("gradients", 1, [elements])])
        {
            Step = new TrainingGradientStep(loss, parameterSha256, parameters)
        };
        return TrainingWorkerPool.RunAsync(pool, payload, job,
            checked(training.LongLength + optimizer.LongLength + basis.LongLength), progress, token);
    }

    internal static async Task<TrainingCheckpoint> TrainAsync(
        byte[] trainingModel, byte[] optimizerModel, byte[] checkpoint, byte[] evalModel,
        IReadOnlyList<NamedOnnxValue> inputs, IReadOnlyList<NamedOnnxValue> targets,
        int epochs, int batchSize, int accumulation, int shardIndex, int shardCount, decimal? learningRate,
        TrainingRoundDto? trainingRound, Func<int, CancellationToken, Task>? reportProgress, CancellationToken token,
        TrainingWorkerPool? pool = null, Func<string, CancellationToken, Task<byte[]>>? download = null)
    {
        token.ThrowIfCancellationRequested();
        if (shardCount > 1 && trainingRound is null)
            throw new InvalidOperationException("A distributed worker requires an explicit training round.");
        var round = trainingRound ?? TrainingShardPlanner.FirstRound(epochs, epochs);
        TrainingShardPlanner.ValidateRound(round);
        if (round.TotalEpochs != epochs || shardCount is < 1 or > TrainingBarrier.MaximumWorkers ||
            shardIndex < 0 || shardIndex >= shardCount || batchSize < 0 || accumulation < 1 ||
            learningRate is <= 0 || round.Workers.Count != 0 ||
            round.IsSynchronous && (batchSize != round.GlobalBatchSize || accumulation != 1 || !learningRate.HasValue))
            throw new InvalidDataException("Invalid training assignment.");

        var payload = new TrainingInputs(trainingModel, optimizerModel, pool);
        var graph = payload.GraphSha256;
        var source = payload.SetSource(checkpoint, round.ExpectedSourceSha256, evalModel, round, download);

        var job = await Task.Run(() =>
        {
            var shared = TrainingFeedPlan.SharedNames(trainingModel, inputs, targets, token);
            var data = TrainingTensorWriter.Write(payload, graph, inputs, targets,
                round, shardIndex, shardCount, token, shared);
            var assignment = new TrainingJob(round, shardIndex, shardCount, data.TotalSamples,
                batchSize, accumulation, learningRate, source, graph, data.WorkloadSha256, data.Tensors);
            TrainingFeedPlan.Verify(trainingModel, inputs, targets, assignment, token);
            return assignment;
        }, token).ConfigureAwait(false);
        var modelBytes = trainingModel.LongLength + optimizerModel.LongLength + evalModel.LongLength +
            (round.BaseCheckpoint?.Bytes ?? checkpoint.LongLength);
        return await TrainingWorkerPool.RunAsync(pool, payload, job, modelBytes, reportProgress, token).ConfigureAwait(false);
    }

    internal static async Task<TrainingCheckpoint> AggregateAsync(
        byte[] trainingModel, byte[] optimizerModel, SubtaskDto.ExecutionSpecDto spec,
        Func<string, CancellationToken, Task<byte[]>> download,
        Func<int, CancellationToken, Task>? reportProgress, CancellationToken token, TrainingWorkerPool? pool = null)
    {
        token.ThrowIfCancellationRequested();
        if (spec.TrainingRound is not { } round || spec.TrainConfig is not { } config ||
            config.Distributed is not { Enabled: true } distributed ||
            string.IsNullOrWhiteSpace(spec.CheckpointUrl) ||
            spec.RunMode != "training-aggregate" || config.Epochs != round.TotalEpochs ||
            distributed.LocalEpochs != round.LocalEpochs ||
            round.Workers is null || spec.CheckpointShardUrls is null ||
            !string.Equals(distributed.AggregationStrategy, round.IsSynchronous
                ? TrainingShardPlanner.SynchronousSgd : TrainingShardPlanner.LocalSgd, StringComparison.OrdinalIgnoreCase) ||
            round.Workers.Count != TrainingShardPlanner.ActiveWorkers(round, distributed.WorkerCount) ||
            spec.CheckpointShardUrls.Count != round.Workers.Count)
            throw new InvalidOperationException("Invalid aggregation assignment.");

        var first = round.Workers[0];
        var batchSize = config.BatchSize ?? 0;
        var accumulation = config.GradientAccumulationSteps ?? 1;
        TrainingBarrier.ValidateCohort(round, round.Workers.Count, batchSize, accumulation, round.Workers);

        var payload = new TrainingInputs(trainingModel, optimizerModel, pool);
        var graph = payload.GraphSha256;
        if (!SameDigest(graph, first.GraphSha256)) throw new InvalidDataException("Training graph changed.");

        var initial = await download(spec.CheckpointUrl, token).ConfigureAwait(false);
        var modelBytes = trainingModel.LongLength + optimizerModel.LongLength + (round.BaseCheckpoint?.Bytes ?? initial.LongLength);
        var source = payload.SetSource(initial, first.SourceSha256, [], round, download);

        // Fetch one at a time after the sandbox checks disk space. Never materialize the whole cohort in memory.
        for (var index = 0; index < round.Workers.Count; ++index)
            payload.AddShard(spec.CheckpointShardUrls[index], round.Workers[index], download);

        var job = new TrainingJob(round, -1, round.Workers.Count, first.TotalSampleCount, batchSize,
            accumulation, config.LearningRate, source, graph, first.WorkloadSha256, []);
        return await TrainingWorkerPool.RunAsync(pool, payload, job, modelBytes, reportProgress, token).ConfigureAwait(false);
    }

    private static bool SameDigest(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
