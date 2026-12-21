using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Auth;

public sealed class AuthOptions
{
    [Range(4096, 65536)] public int MaxBodyBytes { get; set; }
    [Range(1, 1000)] public int AttemptsPerMinute { get; set; }
    [Range(1, 3600)] public int ResetCooldownSeconds { get; set; }
    [Range(1, 1024)] public int ResetQueueCapacity { get; set; }
    [Range(1, 120)] public int ResetDeliveryTimeoutSeconds { get; set; }
    [Range(32, 65536)] public int MaxTrackedKeys { get; set; }
    [Range(1, 64)] public int MaxConcurrentChecks { get; set; }
}
