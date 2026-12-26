using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

internal sealed partial class WeightPhasePlan
{
    // WeightLayout describes both mixers together and the shared router before
    // its expert. In a forward pass each runs *after* the operation it consumes.
    // Grouping by declaration order could reload an entire phase for one gate.
    // Only reorder deferred units. Permanent choices, scales, expert banks and
    // the public, input-independent order of row visits remain intact.
    private static void OrderForInference(TransformerShape model, TensorShape[] tensors, List<Unit> units)
    {
        bool streams = model.Delta?.Streams != null;
        bool routed = model.Experts is { SharedChannels: > 0, SharedAdditive: false };
        if (!streams && !routed) return;

        const string mixer = ".mlp_hyper_connection.";
        const string gate = ".shared_expert_gate.";
        for (int first = 0; first < units.Count; first++)
        {
            var name = tensors[units[first].Start].Name.AsSpan();
            int start = streams ? name.LastIndexOf(mixer, StringComparison.Ordinal) : -1;
            bool afterAttention = start >= 0;
            if (!afterAttention && routed) start = name.LastIndexOf(gate, StringComparison.Ordinal);
            if (start < 0) continue;

            var root = name[..(start + 1)];
            var prefix = name[..(start + (afterAttention ? mixer : gate).Length)];
            int middle = first + 1;
            while (middle < units.Count && tensors[units[middle].Start].Name.AsSpan()
                       .StartsWith(prefix, StringComparison.Ordinal)) middle++;
            int end = middle;
            while (end < units.Count)
            {
                var next = tensors[units[end].Start].Name.AsSpan();
                if (!next.StartsWith(root, StringComparison.Ordinal)) break;
                var path = next[root.Length..];
                if (afterAttention ? !path.StartsWith("linear_attn.", StringComparison.Ordinal) &&
                        !path.StartsWith("self_attn.", StringComparison.Ordinal)
                    : !path.StartsWith("shared_expert.", StringComparison.Ordinal)) break;
                end++;
            }
            if (end > middle)
            {
                // Rotate adjacent groups in place, preserving both internal orders.
                units.Reverse(first, middle - first);
                units.Reverse(middle, end - middle);
                units.Reverse(first, end - first);
            }
            first = end - 1;
        }
    }
}
