namespace InfiniteGPU.Runtime.Delegation;

/// <summary>One serial session owns this LRU. It retains graph layouts, never tensor values or signed URLs.</summary>
internal sealed class RegionGraphCache
{
    private const int MaxEntries = 16;
    private const int MaxBytes = 8 << 20;
    private readonly LinkedList<(TensorRegion Region, byte[] Graph, Contracts.Models.RegionWorkload Workload)> _entries = new();
    private int _bytes;

    internal (byte[] Graph, Contracts.Models.RegionWorkload Workload) GetOrCompile(TensorRegion region, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        for (var entry = _entries.First; entry != null; entry = entry.Next)
        {
            if (!Matches(entry.Value.Region, region)) continue;
            _entries.Remove(entry);
            _entries.AddFirst(entry);
            return (entry.Value.Graph, entry.Value.Workload);
        }
        var (graph, workload) = PortableRegionGraph.Prepare(region, ct);
        if (graph.Length > MaxBytes) return (graph, workload);
        while (_entries.Count >= MaxEntries || graph.Length > MaxBytes - _bytes)
        {
            _bytes -= _entries.Last!.Value.Graph.Length;
            _entries.RemoveLast();
        }
        _entries.AddFirst((region, graph, workload));
        _bytes += graph.Length;
        return (graph, workload);
    }

    private static bool Matches(TensorRegion left, TensorRegion right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Phase != right.Phase || left.InputCount != right.InputCount ||
            left.Steps.Length != right.Steps.Length || !left.Outputs.AsSpan().SequenceEqual(right.Outputs.AsSpan()))
            return false;
        for (int i = 0; i < left.InputCount; ++i)
            if (!left.Values[i].Matches(right.Values[i])) return false;
        for (int i = 0; i < left.Steps.Length; ++i)
        {
            var a = left.Steps[i];
            var b = right.Steps[i];
            if (a.Operation != b.Operation || !a.Inputs.AsSpan().SequenceEqual(b.Inputs.AsSpan())) return false;
        }
        return true;
    }

    internal void Clear()
    {
        _entries.Clear();
        _bytes = 0;
    }
}
