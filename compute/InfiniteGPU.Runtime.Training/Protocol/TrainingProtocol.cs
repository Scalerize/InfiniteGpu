using System;
using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Training;

/// <summary>Local parent/child protocol. The IPC request never contains credentials, URLs or arbitrary file names.</summary>
internal sealed record TrainingJob(
    TrainingRoundDto Round,
    int ShardIndex,
    int ShardCount,
    int TotalSamples,
    int BatchSize,
    int GradientAccumulationSteps,
    decimal? LearningRate,
    string SourceSha256,
    string GraphSha256,
    string WorkloadSha256,
    TrainingTensor[] Tensors)
{
    public TrainingGradientStep? Step { get; init; }
    internal bool SlicesDataset => ShardCount > 1 || BatchSize > 0 && BatchSize < TotalSamples;
}

/// <summary>One gradient per named parameter, packed into a single stream in manifest order.</summary>
internal sealed record TrainingGradientStep(double Loss, string ParameterSha256, TrainingTensor[] Parameters);

internal sealed record TrainingTensor(string Name, int ElementType, long[] Dimensions)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Shared { get; init; }
}

internal sealed record TrainingRequest(Guid Id, TrainingJob Job, bool KeepAlive, long[] InputBytes);

internal sealed record TrainingEvent(int? Progress = null, TrainingCheckpointReportDto? Report = null,
    string? Error = null, int? MaximumMinutes = null, bool SessionReused = false, string? CachedBaseSha256 = null);

internal static class TrainingFiles
{
    internal const string Model = "training.onnx";
    internal const string Optimizer = "optimizer.onnx";
    internal const string Evaluation = "eval.onnx";
    internal const string Source = "source.ckpt";
    internal const string Basis = "base.ckpt";
    internal const string Output = "updated.ckpt";
    internal const int FixedInputs = 5;
    internal static string Tensor(int index) => $"tensor-{index}.bin";
    internal static string Shard(int index) => $"shard-{index}.ckpt";
    // Both endpoints use this exact order. File names never travel through the pipe.
    internal static string Input(int index, bool aggregate) => index switch
    {
        0 => Model, 1 => Optimizer, 2 => Source, 3 => Evaluation, 4 => Basis,
        _ => aggregate ? Shard(index - FixedInputs) : Tensor(index - FixedInputs)
    };
}

[JsonSerializable(typeof(TrainingRequest))]
[JsonSerializable(typeof(TrainingEvent))]
internal partial class TrainingJson : JsonSerializerContext;
