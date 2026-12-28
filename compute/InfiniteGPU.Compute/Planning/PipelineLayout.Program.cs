using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineLayout
{
    // Supplied by trusted inspection, never by model configuration.
    [System.Text.Json.Serialization.JsonIgnore]
    internal OperatorKey? BlockOperator { get; init; }

    public PipelineLayout ForProgram(TensorProgram? source) =>
        source == null ? this : this with { BlockOperator = source.BlockOperator };

    /// <summary>A native block is an opaque region. Only explicit activation boundaries can cross workers.</summary>
    internal ProgramSchedule Schedule(ReadOnlySpan<long?> transfers, CancellationToken ct)
    {
        if (transfers.Length != Blocks.Length - 1) throw new ArgumentException("Expected one range per boundary.");
        var kernel = BlockOperator ?? new OperatorKey("infinitegpu.native", Network.Family.ToString(), 1);
        var values = new ProgramValue[checked(2 + 2 * Blocks.Length)];
        values[0] = new(0, "input", 0, -1, ValueRole.Input);
        values[1] = new(1, "shared", Shared.Resident, -2, ValueRole.Parameter);
        var steps = new ProgramStep[Blocks.Length];
        var previous = values[0];
        for (int i = 0; i < steps.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            int state = 2 + i * 2;
            values[state] = new(state, $"state.{i}", Blocks[i].Resident, -2, ValueRole.Parameter);
            bool terminal = i == steps.Length - 1;
            long? size = terminal ? null : transfers[i];
            var result = new ProgramValue(state + 1, $"value.{i}", size ?? 0L, i,
                terminal ? ValueRole.Output : ValueRole.Intermediate,
                PublicOutput: terminal, CanTransfer: terminal || size.HasValue);
            values[state + 1] = result;
            steps[i] = new(kernel, [previous, values[1], values[state]], [result]) { SourceIndex = i };
            previous = result;
        }
        return ProgramSchedule.Analyze(steps, values, values.Length, ct);
    }
}
