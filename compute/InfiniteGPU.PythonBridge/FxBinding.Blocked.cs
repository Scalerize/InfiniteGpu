using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

public sealed partial class FxBinding
{
    // OneDNN stores an opaque max-pooling workspace in its output descriptor.
    // Replace a private forward result by the logical per-plane positions only
    // when the next call (apart from an out buffer) consumes that workspace.
    private static bool RetainPoolPositions(FxRegion region, int slot, FxAtenCall call)
    {
        if (call.Name is not ("mkldnn_max_pool2d" or "mkldnn_max_pool3d") || call.Overload != "")
            return false;
        int next = slot - region.InputCount + 1;
        if (next >= region.Steps.Count) return false;
        bool destination = region.Steps[next].Call is { Name: "to_mkldnn", Overload: "" };
        if (destination) ++next;
        return next < region.Steps.Count &&
            region.Steps[next].Call is { Slots: [_, var result, var source, ..] } consumer &&
            consumer.Name == call.Name + "_backward" && consumer.Overload == (destination ? "out" : "") &&
            result == slot && source == call.Slots[0];
    }

    private static void ProvePoolPositions(FxAtenCall call, int expected, int inputs,
        List<RegionStep> steps, IndexedPoolAdjoint reverse)
    {
        if (expected < inputs || call.Slots[1] != expected ||
            steps[expected - inputs] is not
                { Operation: IndexedPooling { Indices: true, Windows: { } used }, Inputs: [var plane] } ||
            plane != call.Slots[2] || reverse.Positions.Windows is not { } requested ||
            !requested.Axes.AsSpan().SequenceEqual(used.Axes.AsSpan()))
            throw new NotSupportedException("Pooling positions require a matching forward call on the same input.");
    }
}

