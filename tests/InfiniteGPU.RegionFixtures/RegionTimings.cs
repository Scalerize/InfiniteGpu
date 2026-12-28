using System.Collections.Immutable;
using System.Diagnostics;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.TestHost;

/// <summary>Cold compilation and invocation are distinct. Warm invocations keep their real
/// input/output copies. Do not time a placement that has not passed the strict comparison.</summary>
internal readonly record struct RegionTimings(long CompileTicks, long FirstTicks, long WarmTicks,
    long ThreadBytes, int Samples, long TensorBytes)
{
    internal static RegionTimings Measure(ICompiledRegion compiled, ExecutionTarget target, TensorRegion region,
        IReadOnlyList<byte[]> inputs, ImmutableArray<byte[]> expected, ImmutableArray<ImmutableArray<long>> shapes,
        long preparation, long first, CancellationToken token)
    {
        // A stateful draw must never be repeated for a timing sample. Bound the total
        // working set and latency on exceptionally large or slow synthetic cases.
        if (region.HasRandomDraws || region.TensorBytes > 16L << 20 || first > Stopwatch.Frequency / 5)
            return new(preparation, first, 0, 0, 0, region.TensorBytes);
        const int repeats = 5;
        Span<long> times = stackalloc long[repeats];
        Span<long> allocations = stackalloc long[repeats];
        for (int i = 0; i < repeats; ++i)
        {
            token.ThrowIfCancellationRequested();
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long begin = Stopwatch.GetTimestamp();
            var actual = compiled.RunWithDimensions(inputs, token, out var dimensions);
            times[i] = Stopwatch.GetTimestamp() - begin;
            allocations[i] = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (compiled.ObservedTarget != target ||
                !PlacementWitness.Matches(region, expected, actual, shapes, dimensions))
                throw new InvalidDataException("A repeated run changed placement, output shape or values.");
        }
        times.Sort();
        allocations.Sort();
        return new(preparation, first, times[repeats / 2], allocations[repeats / 2], repeats, region.TensorBytes);
    }
}
