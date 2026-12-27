using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Check public ports only. Initializers and values internal to a stage may use other representations.</summary>
public static class TensorPorts
{
    // Older manual forms can omit a type or supply a display hint. The compiler
    // verifies the actual tensor before scheduling any exchange.
    public static bool CanDescribe(string? dataType) =>
        !Enum.TryParse<ScalarType>(dataType, ignoreCase: true, out var type) ||
        type == ScalarType.Unknown || !Enum.IsDefined(type) || KernelProfileDto.CanTransfer((int)type);

    public const string Guidance =
        "Export the model with dense numeric or boolean inputs and outputs. Packed weights can stay inside the graph.";
}
