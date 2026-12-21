using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Inference.Application;

public sealed class InferenceOptions
{
    [Range(0, 180)] public int MaxWaitSeconds { get; set; }
    [Range(1, 1024)] public int MaxWaiters { get; set; }
    [Range(1, 64)] public int MaxBodyMiB { get; set; }
    [Range(1, 1024)] public int MaxBinaryFiles { get; set; }
    [Range(1024, 100000)] public int MaxQueuedPerTask { get; set; }
    [Range(1, 256)] public int MaxConcurrentRequests { get; set; }
}
