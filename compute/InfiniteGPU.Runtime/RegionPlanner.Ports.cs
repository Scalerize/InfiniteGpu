using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed partial class RegionPlanner
{
    /// <summary>Partition a connected graph in program order. No recomputation, reassociation or added operators.</summary>
    internal static (ImmutableArray<Slice> Parts, int[] Last) SplitForPorts(
        TensorRegion region, int ports, CancellationToken ct, Func<PortableOperation, int>? compatibility = null,
        int? inputPorts = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ports);
        int inputLimit = inputPorts ?? ports;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputLimit);
        var last = LastUses(region);
        var parts = ImmutableArray.CreateBuilder<Slice>();
        var inputs = new HashSet<int>();
        var live = new HashSet<int>();
        for (int start = 0; start < region.Steps.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int first = region.InputCount + start, end = start, terminal = 0;
            inputs.Clear();
            live.Clear();
            bool managed = ManagedCpu.RequiresManaged(region.Steps[start].Operation);
            int group = 0;
            // Distinct external inputs and terminal outputs can only increase.
            // Temporary values can instead die before the next valid cut.
            for (int i = start; i < region.Steps.Length; ++i)
            {
                ct.ThrowIfCancellationRequested();
                if (ManagedCpu.RequiresManaged(region.Steps[i].Operation) != managed) break;
                // A zero group can be fused with either neighbor. Start the
                // check again after a cut forced by ports or a managed kernel.
                int next = managed ? 0 : compatibility?.Invoke(region.Steps[i].Operation) ?? 0;
                if (next != 0 && group != 0 && next != group) break;
                if (next != 0) group = next;
                foreach (int id in region.Steps[i].Inputs)
                {
                    if (id < first) inputs.Add(id);
                    else if (last[id] == i) live.Remove(id);
                }
                int slot = region.InputCount + i;
                if (last[slot] == region.Steps.Length) ++terminal;
                if (inputs.Count > inputLimit || terminal > ports) break;
                if (last[slot] > i) live.Add(slot);
                if (live.Count <= ports && !region.IsPairedResult(i + 1)) end = i + 1;
            }
            if (start == end)
                throw new NotSupportedException($"Region operation {start} cannot fit in a {ports}-port assignment.");
            var previous = parts.Count == 0 ? ImmutableArray<int>.Empty : parts[^1].Inputs;
            var part = SliceOf(region, last, start, end, ct, previous);
            if (part == null || part.Inputs.Length > inputLimit || part.Outputs.Length > ports)
                throw new InvalidDataException("Invalid bounded region partition.");
            parts.Add(part);
            start = end;
        }
        return (parts.ToImmutable(), last);
    }
}
