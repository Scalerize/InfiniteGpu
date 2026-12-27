using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Keep an immutable unpacking expression beside its first real consumer.
/// Reconstruct the proof from operands each time, including on an already lowered
/// stage. Neither names nor a transmitted annotation can mark a computation static.</summary>
internal static class PackedPreparations
{
    [Flags]
    private enum Source : byte { Live = 0, Static = 1, Unpacked = 2 }

    internal static void Attach(Operation[] nodes, IReadOnlySet<string>? mutable, CancellationToken token)
    {
        if (!Array.Exists(nodes, Unpacks)) return;
        var sources = new Source[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var step = nodes[i];
            if (!Pure(step) || mutable != null && step.Outputs.Any(t => mutable.Contains(t.Name)))
            {
                if (step.IsWeightPreparation) sources[i] = Source.Static;
                continue;
            }

            var source = Unpacks(step) ? Source.Static | Source.Unpacked : Source.Static;
            foreach (var input in step.Inputs)
            {
                if (input.Producer == TensorEdge.Weight) continue;
                var parent = input.Producer < 0 ? Source.Live : sources[input.Producer];
                if ((parent & Source.Static) == 0) source &= ~Source.Static;
                source |= parent & Source.Unpacked;
            }
            sources[i] = source;
        }

        // Include only the immutable dependencies of a conversion (e.g. scale
        // indices for a partial block). Stop at every live feed and state update.
        for (int i = nodes.Length - 1; i >= 0; --i)
        {
            token.ThrowIfCancellationRequested();
            if ((sources[i] & Source.Unpacked) == 0) continue;
            var step = nodes[i];
            if ((sources[i] & Source.Static) != 0 && !step.IsWeightPreparation)
                nodes[i] = step with { IsWeightPreparation = true };
            foreach (var input in step.Inputs)
                if (input.Producer >= 0 && sources[input.Producer] == Source.Static)
                    sources[input.Producer] |= Source.Unpacked;
        }
    }

    private static bool Unpacks(Operation step) =>
        step.Operator is { Domain: "", Name: "Cast" } && step.Inputs is [var input] &&
        LowPrecision.IsInternal(input.Layout.ElementType) && step.Outputs is [{ CanTransfer: true }];

    private static bool Pure(Operation step) => step.Operator is
    {
        Domain: "",
        Name: "Cast" or "Identity" or "Gather" or "Squeeze" or "Unsqueeze" or "Reshape"
            or "Range" or "Div" or "Sub" or "Mul"
    };
}
