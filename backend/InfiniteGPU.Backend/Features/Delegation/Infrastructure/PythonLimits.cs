using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Delegation.Infrastructure;

/// <summary>Applies to new sender-driven sessions. The accepted quote fixes both budgets until expiry.</summary>
internal sealed class PythonLimits
{
    [Range(1, RegionLimits.CallCeiling)]
    public int MaxCalls { get; set; } = 4_096;

    [Range(1, RegionLimits.OperationCeiling)]
    public int MaxOperations { get; set; } = 1_048_576;
}
