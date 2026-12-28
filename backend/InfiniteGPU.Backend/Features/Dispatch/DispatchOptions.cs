using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Dispatch;

public sealed class DispatchOptions
{
    // Applies to personal and public providers. Missing configuration keeps phones offline.
    public bool PhoneSharingEnabled { get; set; }
    [Range(0, 5000)] public int ActivationJoinMilliseconds { get; set; } = 2000;
    [Range(1, 45)] public int ActivationNegotiationSeconds { get; set; } = 8;
    [Range(60, 3600)] public int LeaseSeconds { get; set; }
    [Range(1, 120)] public int SweepSeconds { get; set; }
    [Range(1, 5000)] public int RefitIntervalMilliseconds { get; set; } = 100;
    [Range(1, 32)] public int MaxAttempts { get; set; }
    [Range(1, 32)] public int MaxParallelPerDevice { get; set; }
    [Range(1, 128)] public int BatchSize { get; set; }
    [Range(1, int.MaxValue)] public int OfferLimit { get; set; } = 128;
    [Range(1, 1440)] public int MaxProfileAgeMinutes { get; set; } = 10;
    [Range(1, 256)] public int CandidateWindow { get; set; }
    [Range(1, 250)] public int PageSize { get; set; }
    [Range(1, 256)] public int CacheEntries { get; set; }
    [Range(4096, 1_048_576)] public int MaxResultBytes { get; set; }
}
