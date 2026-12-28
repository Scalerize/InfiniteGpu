using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Split the argument lists into simultaneous, independent optimizer lanes.
/// Only resulting tensor versions enter the region. There is no mutable list on the wire.</summary>
internal static class FxOptimizers
{
    internal static (int[][] Results, Dictionary<int,int> Updates) Emit(FxAtenCall call, int inputCount, List<FxStep> steps)
    {
        var schema = call.Resolve();
        if (AtenOperations.IsScaling(schema)) return Scale(call, inputCount, steps);
        int ports = AtenOperations.OptimizerPorts(schema);
        int width = AtenOperations.OptimizerOperands(schema);
        int lr = AtenOperations.HasTensorRate(schema) ? 1 : 0;
        bool output = schema.Inputs[^1].Out;
        int lists = width - lr;
        int lanes = (call.Slots.Length - lr) / lists;
        if (lanes is < 1 or > 64 || lanes * lists + lr != call.Slots.Length ||
            ports * lanes > TensorRegion.MaximumSteps - steps.Count || call.Map != null)
            throw Invalid();
        int[][] groups = [.. Enumerable.Range(0, ports).Select(_ => new int[lanes])];
        var updates = new Dictionary<int,int>();
        int end = inputCount + steps.Count;
        if (call.Slots.Any(slot => (uint)slot >= end)) throw Invalid();
        int parameters = lists - (output ? 1 : 0);
        for (int lane = 0; lane < lanes; ++lane)
        {
            int[] slots = new int[width];
            for (int field = 0; field < parameters; ++field) slots[field] = call.Slots[field * lanes + lane];
            if (lr == 1) slots[parameters] = call.Slots[parameters * lanes];
            if (output) slots[^1] = call.Slots[call.Slots.Length - lanes + lane];
            for (int port = 0; port < ports; ++port)
            {
                int next = inputCount + steps.Count;
                var step = new FxStep(FxOp.Aten, slots[0], Call: call with { Slots = slots, Output = port });
                step.Validate(next);
                steps.Add(step);
                groups[port][lane] = next;
                if (schema.WritesState && !updates.TryAdd(output && port == 0 ? slots[^1] : slots[port], next))
                    throw Invalid();
            }
        }
        return (groups, updates);

        static NotSupportedException Invalid() => new("Optimizer lists must have matching lengths and disjoint destinations.");
    }

    private static (int[][] Results, Dictionary<int,int> Updates) Scale(FxAtenCall call, int inputCount, List<FxStep> steps)
    {
        var schema = call.Resolve();
        int ports = AtenOperations.ScalePorts(schema, call.Slots.Length);
        if (ports < 2 || call.Map != null || call.Slots.Length > 64 ||
            ports > TensorRegion.MaximumSteps - steps.Count ||
            call.Slots.Any(slot => (uint)slot >= inputCount + steps.Count))
            throw new NotSupportedException("Invalid scale state.");
        int first = inputCount + steps.Count;
        var updates = new Dictionary<int,int>();
        for (int port = 0; port < ports; ++port)
        {
            var step = new FxStep(FxOp.Aten, call.Slots[0], Call: call with { Output = port });
            step.Validate(first + port);
            steps.Add(step);
            if (schema.WritesState)
            {
                int target = schema.Overload == "out" && port != ports - 1
                    ? call.Slots[ports + 1 + port] : call.Slots[port];
                if (!updates.TryAdd(target, first + port))
                    throw new NotSupportedException("Scale updates require distinct storage.");
            }
        }
        return ([[.. Enumerable.Range(first, ports - 1)], [first + ports - 1]], updates);
    }
}
