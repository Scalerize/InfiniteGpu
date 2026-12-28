using InfiniteGPU.Compute.Operators;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>Plan a bounded expansion before creating any nodes for a provider.</summary>
public static class RecurrentPlan
{
    // One budget for the entire executable. Never unroll an unbounded or symbolic sequence.
    public const int NodeBudget = 16384;

    // Single forward sequences have a native DirectML implementation. Some drivers stop
    // inside native graph compilation with multiple states, before returning an ORT error.
    public static bool NativeSequence(RecurrentLayer op) => op is
    {
        Layout: RecurrentLayout.Grouped, Output: RecurrentOutput.Sequence,
        Direction: RecurrentDirection.Forward, BatchFirst: false,
        Ports: { Lengths: false, Hidden: false, Cell: false, Peepholes: false }
    };

    internal static bool NativeSequence(TensorRegion region, int index, RecurrentLayer op) =>
        NativeSequence(op) && !region.SharesRecurrent(index + 1);

    internal static bool Reserve(RecurrentLayer op, long frames, ref int remaining)
    {
        int kernels = op.Layers * op.Directions;
        int perFrame = op.Kind == OperationKind.RNN ? 20 : 48;
        int available = remaining / kernels - 96;
        if (frames < 1 || frames > available / perFrame) return false;
        remaining -= kernels * (96 + (int)frames * perFrame);
        return true;
    }

    public static bool RequiresExpansion(TensorRegion region)
    {
        if (region.RecurrentScratch == 0) return false;
        for (int i = 0; i < region.Steps.Length; i++)
            if (region.Steps[i].Operation is RecurrentLayer op && !NativeSequence(region, i, op)) return true;
        return false;
    }

    public static bool CanExpand(TensorRegion region, bool directMl)
    {
        long available = region.TensorBudget - region.TensorBytes;
        if (directMl) available -= region.IndexExpansionBytes;
        if (available < 0) return false;
        if (region.RecurrentScratch == 0 || directMl && !RequiresExpansion(region)) return true;
        if (region.RecurrentScratch > available) return false;
        int remaining = NodeBudget;
        for (int i = 0; i < region.Steps.Length; i++)
        {
            var step = region.Steps[i];
            if (step.Operation is not RecurrentLayer op || region.SharesRecurrent(i) ||
                directMl && NativeSequence(region, i, op)) continue;
            long frames = op.Layout switch
            {
                RecurrentLayout.Cell => 1,
                RecurrentLayout.Packed => region.Values[step.Inputs[1]].Dimensions[0],
                _ => region.Values[step.Inputs[0]].Dimensions[op.BatchFirst ? 1 : 0]
            };
            if (!Reserve(op, frames, ref remaining)) return false;
        }
        return true;
    }
}
