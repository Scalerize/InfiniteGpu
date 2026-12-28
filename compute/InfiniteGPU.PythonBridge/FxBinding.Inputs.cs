using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

public sealed partial class FxBinding
{
    // A compact plan must not transfer a tensor consumed exclusively as sender-side
    // metadata (for example the concrete dimensions in _reshape_from_tensor).
    private static int CompactArguments(HashSet<int>? metadata, int arguments, List<TensorSpec> specs,
        List<byte[]> data, List<RegionStep> steps, int[] outputs)
    {
        if (metadata == null) return arguments;
        foreach (var step in steps)
            foreach (int slot in step.Inputs) metadata.Remove(slot);
        foreach (int slot in outputs) metadata.Remove(slot);
        if (metadata.Count == 0) return arguments;

        int inputs = specs.Count;
        var remap = new int[inputs + steps.Count];
        int kept = 0;
        for (int i = 0; i < inputs; ++i)
        {
            if (i < arguments && metadata.Contains(i)) continue;
            specs[kept] = specs[i];
            data[kept] = data[i];
            remap[i] = kept++;
        }
        int removed = inputs - kept;
        specs.RemoveRange(kept, removed);
        data.RemoveRange(kept, removed);
        for (int i = 0; i < steps.Count; ++i)
        {
            remap[inputs + i] = kept + i;
            steps[i] = steps[i] with { Inputs = [.. steps[i].Inputs.Select(slot => remap[slot])] };
        }
        for (int i = 0; i < outputs.Length; ++i) outputs[i] = remap[outputs[i]];
        return arguments - removed;
    }

    private static AtenBinding CheckPredicate(FxAtenCall call, IReadOnlyList<FxTensor> inputs, TensorSpec[] operands)
    {
        if (call.Slots is not [var predicate] || (uint)predicate >= inputs.Count ||
            call.Arguments.Values.Length != 0 || call.Output != 0 || call.Parts != 0)
            throw new NotSupportedException("The assertion needs a concrete Boolean input.");
        return AtenOperations.BindCheckedTensor(call.Resolve(), operands[0], inputs[predicate].Data);
    }
}
