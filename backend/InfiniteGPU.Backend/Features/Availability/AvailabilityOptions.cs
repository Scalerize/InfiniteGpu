using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Availability;

internal sealed class AvailabilityOptions
{
    [Range(1, 15)] public int TimeoutSeconds { get; set; }
    [Range(1, 300)] public int HealthySeconds { get; set; }
    [Range(1, 60)] public int UnhealthySeconds { get; set; }
}
