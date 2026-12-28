using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Source contracts, bound operands and liveness for one invocation. No input data is retained.</summary>
public sealed record RegionProgram(RegionPhase Phase, ImmutableArray<ProgramValue> Values,
    ImmutableArray<ProgramStep> Steps, ImmutableArray<int> Outputs, ProgramSchedule Schedule)
{
    public ReadOnlySpan<ProgramStep> StepsFor(RegionPlacement placement) =>
        Steps.AsSpan(placement.FirstStep, placement.StepCount);
}

public sealed partial class TensorRegion
{
    /// <summary>Materialize the common graph only when a caller inspects an invocation or its placements.</summary>
    public RegionProgram DescribeProgram(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var outputs = Outputs.ToHashSet();
        var values = new ProgramValue[Values.Length];
        for (int id = 0; id < values.Length; id++)
        {
            cancellation.ThrowIfCancellationRequested();
            var spec = Values[id];
            bool external = outputs.Contains(id);
            var role = OperandRole(id);
            int producer = id - InputCount;
            if (id < InputCount)
                producer = role is ValueRole.Constant or ValueRole.Parameter ? -2 : -1;
            else if (external && !Steps[producer].IsIntermediate)
                role = Phase == RegionPhase.Backward ? ValueRole.Gradient : ValueRole.Output;

            var shape = new ValueShape(spec.Type, [.. spec.Dimensions.Select(static size => new Axis(size))]);
            values[id] = new(id, $"t{id}", spec.Bytes, producer, role, shape, external);
        }

        var steps = new ProgramStep[Steps.Length];
        for (int i = 0; i < steps.Length; i++)
        {
            var step = Steps[i];
            var key = new OperatorKey("infinitegpu.portable", step.Operation.Kind.ToString(), 1);
            steps[i] = new(key, [.. step.Inputs.Select(id => values[id])], [values[InputCount + i]])
            {
                SourceIndex = step.SourceIndex < 0 ? i : step.SourceIndex,
                Semantics = step.Operation,
                Contract = step.Contract
            };
        }
        var schedule = ProgramSchedule.Analyze(steps, values, values.Length, cancellation);
        return new(Phase, [.. values], [.. steps], Outputs, schedule);
    }
}
