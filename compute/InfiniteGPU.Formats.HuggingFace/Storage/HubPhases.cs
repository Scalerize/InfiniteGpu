using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.Compute.Storage;

/// <summary>The host accepts only an ordinal from the prevalidated assignment.
/// No path, URL, range or per-token detail is supplied by the calculation process.</summary>
public sealed class HubPhases
{
    private readonly Func<int, CancellationToken, Task<HubTransfer>> _load;
    private int _busy;
    private int _active = -1;
    public long Capacity { get; }
    public int Count { get; }
    public HubTransfer Transfer { get; private set; }

    internal HubPhases(long capacity, int count, HubTransfer initial, Func<int, CancellationToken, Task<HubTransfer>> load)
    {
        Capacity = capacity;
        Count = count;
        Transfer = initial;
        _load = load;
    }

    public async Task LoadAsync(int phase, CancellationToken ct)
    {
        if ((uint)phase >= (uint)Count) throw new InvalidDataException("Unknown weight phase.");
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _busy, 1) != 0)
            throw new InvalidOperationException("A weight phase is already loading.");
        try
        {
            if (_active == phase) return;
            _active = -1;
            var next = await _load(phase, ct);
            var prior = Transfer;
            checked
            {
                Transfer = new(prior.AssignedBytes + next.AssignedBytes,
                    prior.DownloadedBytes + next.DownloadedBytes, prior.Tensors + next.Tensors,
                    prior.Requests + next.Requests, prior.ReusedBytes + next.ReusedBytes)
                {
                    NetworkBytes = prior.NetworkBytes + next.NetworkBytes
                };
            }
            _active = phase;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }
}
