using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Auth;

public sealed class AuthOptions
{
    [Range(4096, 65536)] public int MaxBodyBytes { get; set; }
    [Range(1, 1000)] public int AttemptsPerMinute { get; set; }
    [Range(1, 3600)] public int ResetCooldownSeconds { get; set; }
    [Range(3, 30)] public int RegistrationLifetimeMinutes { get; set; } = 10;
    [Range(15, 180)] public int RegistrationCooldownSeconds { get; set; } = 60;
    [Range(1, 10)] public int RegistrationAttempts { get; set; } = 5;
    [Range(1, 30)] public int RegistrationDeliveryTimeoutSeconds { get; set; } = 10;
    [Range(1, 1024)] public int ResetQueueCapacity { get; set; }
    [Range(1, 120)] public int ResetDeliveryTimeoutSeconds { get; set; }
    [Range(32, 65536)] public int MaxTrackedKeys { get; set; }
    [Range(1, 64)] public int MaxConcurrentChecks { get; set; }
}
