using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Lower the two masked coordinate forms to the existing Where and
/// GatherND/ScatterND kernels. The regular region validator checks every index,
/// including masked-off rows, before any execution or transfer.</summary>
internal static class MaskedCoordinates
{
    internal static AtenBinding Bind(FxAtenCall call, TensorSpec[] operands, RegionPhase phase, ref int count)
    {
        bool updating = call.Name == "_unsafe_masked_index_put_accumulate";
        int columns = operands.Length - (updating ? 3 : 2);
        if (phase != RegionPhase.Inference || call.Map != null || columns is < 1 or > 8 ||
            operands[0].Type != ScalarType.Float32 || operands[1].Type != ScalarType.Bool ||
            operands.Any(x => x.VariableAxis != null))
            throw new NotSupportedException("Expected static masked floating-point coordinates.");

        var op = IndexedOperation.Columns(updating ? OperationKind.ScatterND : OperationKind.GatherND,
            columns, updating ? ScatterReduction.Add : ScatterReduction.None);
        var result = RegionShapes.Infer(op, [operands[0], .. operands.AsSpan(2)]);
        var selected = updating ? operands[^1] : result;
        var where = RegionShapes.Infer(new TensorOperation(OperationKind.Where),
            [operands[1], selected, new(ScalarType.Float32, [])]);
        if (!selected.Matches(where)) throw new InvalidDataException("A mask cannot enlarge its selection.");
        float fill = updating ? 0f : call.Arguments.Values is [var scalar]
            ? AtenOperations.FloatLiteral(scalar) : throw new InvalidDataException("Missing fill.");
        count++;
        // Keep the mask and literal as the last two references through graph
        // compaction. Both become ordinary operands of a separate Where below.
        return new(op, [0, .. Enumerable.Range(2, operands.Length - 2), 1, operands.Length],
            [new(ScalarType.Float32, BitConverter.GetBytes(fill))], result);
    }

    internal static List<RegionStep> Lower(int inputs, List<RegionStep> steps, int[] returns,
        int count, CancellationToken token)
    {
        if (steps.Count + count > Runtime.TensorRegion.MaximumSteps)
            throw new InvalidDataException("Masked selections exceed the operation limit.");
        var lowered = new List<RegionStep>(steps.Count + count);
        int[] remap = new int[steps.Count];
        var where = new TensorOperation(OperationKind.Where);
        for (int i = 0; i < steps.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var step = steps[i];
            var slots = step.Inputs.Select(Slot).ToArray();
            if (step.Contract?.Schema?.Name is "_unsafe_masked_index" or "_unsafe_masked_index_put_accumulate")
            {
                int mask = slots[^2], fill = slots[^1], next = inputs + lowered.Count;
                if (step.Operation.Kind == OperationKind.ScatterND)
                {
                    lowered.Add(new(where, [mask, slots[^3], fill]) { SourceIndex = step.SourceIndex });
                    slots[^3] = next;
                    lowered.Add(step with { Inputs = [.. slots.AsSpan(0, slots.Length - 2)] });
                }
                else
                {
                    lowered.Add(step with { Inputs = [.. slots.AsSpan(0, slots.Length - 2)] });
                    lowered.Add(new(where, [mask, next, fill]) { SourceIndex = step.SourceIndex });
                }
            }
            else lowered.Add(step with { Inputs = [.. slots] });
            remap[i] = inputs + lowered.Count - 1;
        }
        if (lowered.Count != steps.Count + count) throw new InvalidDataException("Incomplete masked selection.");
        for (int i = 0; i < returns.Length; i++) returns[i] = Slot(returns[i]);
        return lowered;

        int Slot(int id) => id < inputs ? id : remap[id - inputs];
    }
}
