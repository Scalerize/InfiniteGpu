using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Inference.Application;

public sealed class InferenceOptions
{
    [Range(1, 2047)] public int MaxModelMiB { get; set; } = 1536;
    [Range(0, 512)] public int MaxExternalModelGiB { get; set; }
    [Range(1, 2047)] public int MaxInputMiB { get; set; } = 256;
    [Range(1, 256)] public int MaxStages { get; set; } = 256;
    [Range(1, 1024)] public int MaxMicroBatches { get; set; } = 1024;
    [Range(1, 4096)] public int MaxStageRuns { get; set; } = 4096;
    [Range(1, 1024)] public int MaxItems { get; set; } = 1024;
    [Range(2, 256)] public int MaxTrainingWorkers { get; set; } = 256;
    [Range(1, 16)] public int MaxTensorTextMiB { get; set; } = 16;
    [Range(1, 10000)] public int MaxEpochs { get; set; } = 10000;
    [Range(1, 10000)] public int MaxLocalEpochs { get; set; } = 10000;
    [Range(1, 10000)] public int MaxGradientAccumulationSteps { get; set; } = 10000;
    [Range(1, 10000000)] public int MaxTrainingSteps { get; set; } = 10000000;
    [Range(0, 180)] public int MaxWaitSeconds { get; set; }
    [Range(1, 1024)] public int MaxWaiters { get; set; }
    [Range(1, 64)] public int MaxBodyMiB { get; set; }
    [Range(1, 1024)] public int MaxBinaryFiles { get; set; }
    [Range(1024, 100000)] public int MaxQueuedPerTask { get; set; }
    [Range(1, 256)] public int MaxConcurrentRequests { get; set; }
}
