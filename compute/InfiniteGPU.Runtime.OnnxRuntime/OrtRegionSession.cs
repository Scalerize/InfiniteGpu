using System.Collections.Immutable;
using System.Security.Cryptography;

namespace InfiniteGPU.Runtime.OnnxRuntime;

/// <summary>
/// A private cache for one account, execution session and immutable provider instance.
/// The owner must dispose it on logout, cancellation or provider/driver change.
/// Only compiled, stateless programs are retained. The byte limit covers model and tensor
/// extents, not a provider's opaque native allocations. Never share a live DML session.
/// </summary>
public sealed class OrtRegionSession : IRegionProgramCache, IDisposable
{
    private sealed record Entry(string Key, long Bytes, ICompiledRegion Program);

    private readonly OrtRegionBackend backend;
    private readonly int maxEntries;
    private readonly long maxBytes;
    private readonly Lock gate = new();
    private readonly LinkedList<Entry> idle = [];
    private bool closed;
    private long bytes;
    private long hits;

    public ExecutionTarget Target => backend.Target;
    public bool SupportsVariableOutputs => true;
    public TrainingCapabilities Training => backend.Training;
    public InfiniteGPU.Contracts.Models.TrainingRegionTimingsDto? TrainingTimings => backend.TrainingTimings;
    public long RequiredBytes(TensorRegion region) => backend.RequiredBytes(region);
    public IRegionBackend Bind(TensorRegion region)
    {
        if (!region.RequiresManaged) return this;
        lock (gate) ObjectDisposedException.ThrowIf(closed, this);
        return ManagedCpu.Resolve(this, region, allowVectors: false);
    }
    public long CacheHits { get { lock (gate) return hits; } }
    public int CachedPrograms { get { lock (gate) return idle.Count; } }

    public OrtRegionSession(OrtRegionBackend backend, int maxEntries, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        this.backend = backend;
        this.maxEntries = maxEntries;
        this.maxBytes = maxBytes;
    }

    public bool CanRetain(TensorRegion region, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (gate) ObjectDisposedException.ThrowIf(closed, this);
        if (region.HasRandomDraws || !TrainingPhasePolicy.AllowsRegion(this, region) || !backend.Supports(region) ||
            RequiredBytes(region) >= maxBytes) return false;
        var slices = backend.CpuSlices(region, cancellation);
        if (slices.IsEmpty) return backend.Model(region, cancellation).LongLength <= maxBytes - RequiredBytes(region);
        if (slices.Length > maxEntries || slices.Length > RegionPlanner.MaxParts) return false;
        long remaining = maxBytes;
        foreach (var slice in slices)
        {
            long bytes = checked(RequiredBytes(slice.Program) + backend.Model(slice.Program, cancellation).LongLength);
            if (bytes > remaining) return false;
            remaining -= bytes;
        }
        return true;
    }

    /// <summary>Release unused native programs without interrupting an active borrow.</summary>
    public void Trim()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            while (idle.Count > 0) EvictLast();
        }
    }

    public ICompiledRegion Compile(TensorRegion region, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (gate) ObjectDisposedException.ThrowIf(closed, this);
        if (!TrainingPhasePolicy.AllowsRegion(this, region)) throw new RegionUnavailableException(Target);
        var slices = backend.CpuSlices(region, cancellation);
        if (!slices.IsEmpty) return ManagedCpu.CompileNative(this, region, slices, cancellation);
        // A live executable owns its generator. Never lend its state to a fresh invocation.
        if (region.HasRandomDraws) return backend.Compile(region, cancellation);
        byte[] model = backend.Model(region, cancellation);
        // Includes graph edges, embedded constants, types, concrete dimensions and output order.
        string key = $"{region.Phase}/{Convert.ToHexString(SHA256.HashData(model))}";
        long size = RequiredBytes(region);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            cancellation.ThrowIfCancellationRequested();
            for (var node = idle.First; node != null; node = node.Next)
            {
                if (node.Value.Key != key) continue;
                idle.Remove(node);
                bytes -= node.Value.Bytes;
                hits++;
                return new Lease(this, node.Value);
            }
        }

        var program = backend.CompileModel(model, region, cancellation, out long modelBytes);
        size = checked(modelBytes + size);
        lock (gate)
        {
            if (!closed && !cancellation.IsCancellationRequested)
                return new Lease(this, new Entry(key, size, program));
        }
        program.Dispose();
        cancellation.ThrowIfCancellationRequested();
        throw new ObjectDisposedException(nameof(OrtRegionSession));
    }

    private void Return(Entry entry)
    {
        lock (gate)
        {
            if (!closed && entry.Bytes <= maxBytes && !idle.Any(item => item.Key == entry.Key))
            {
                while (idle.Count >= maxEntries || bytes > maxBytes - entry.Bytes) EvictLast();
                idle.AddFirst(entry);
                bytes += entry.Bytes;
                return;
            }
        }
        entry.Program.Dispose();
    }

    private void EvictLast()
    {
        var entry = idle.Last!.Value;
        idle.RemoveLast();
        bytes -= entry.Bytes;
        entry.Program.Dispose();
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            while (idle.Count > 0) EvictLast();
        }
    }

    private sealed class Lease(OrtRegionSession owner, Entry entry) : ICompiledRegion
    {
        public ExecutionTarget? ObservedTarget => entry.Program.ObservedTarget;
        private readonly Lock usage = new();
        private bool disposed;
        private bool failed;

        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken cancellation) =>
            RunWithDimensions(inputs, cancellation, out _);

        public ImmutableArray<byte[]> RunWithDimensions(IReadOnlyList<byte[]> inputs, CancellationToken cancellation,
            out ImmutableArray<ImmutableArray<long>> dimensions)
        {
            lock (usage)
            {
                ObjectDisposedException.ThrowIf(disposed || failed, this);
                lock (owner.gate) ObjectDisposedException.ThrowIf(owner.closed, owner);
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    return entry.Program.RunWithDimensions(inputs, cancellation, out dimensions);
                }
                catch
                {
                    failed = true;
                    throw;
                }
            }
        }

        public void Dispose()
        {
            lock (usage)
            {
                if (disposed) return;
                disposed = true;
                if (failed) entry.Program.Dispose();
                else owner.Return(entry);
            }
        }
    }
}
