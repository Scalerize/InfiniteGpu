using System.Diagnostics;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.TestHost;

/// <summary>Observe a synthetic CPU case and independently try it on each requested strict backend.</summary>
internal sealed class PlacementWitness(IRegionBackend cpu, IReadOnlyList<IRegionBackend> targets,
    Action<TensorRegion, ExecutionTarget, string, string, ImmutableArray<ImmutableArray<long>>> collect,
    Action<RegionTimings>? observe = null) : IRegionBackend
{
    public ExecutionTarget Target => cpu.Target;
    public bool SupportsVariableOutputs => cpu.SupportsVariableOutputs;
    public TrainingCapabilities Training => cpu.Training;
    public IRegionBackend Bind(TensorRegion region)
    {
        var selected = cpu.Bind(region);
        return ReferenceEquals(selected, cpu) ? this : new PlacementWitness(selected, targets, collect, observe);
    }

    public ICompiledRegion Compile(TensorRegion region, CancellationToken cancellation)
    {
        long start = Stopwatch.GetTimestamp();
        var reference = cpu.Compile(region, cancellation);
        return new Witness(reference, this, region, Stopwatch.GetTimestamp() - start);
    }

    private sealed class Witness(ICompiledRegion reference, PlacementWitness owner, TensorRegion region, long prepare) : ICompiledRegion
    {
        public ExecutionTarget? ObservedTarget => reference.ObservedTarget;
        public void Dispose() => reference.Dispose();

        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken cancellation) =>
            RunWithDimensions(inputs, cancellation, out _);

        public ImmutableArray<byte[]> RunWithDimensions(IReadOnlyList<byte[]> inputs, CancellationToken cancellation,
            out ImmutableArray<ImmutableArray<long>> dimensions)
        {
            long start = Stopwatch.GetTimestamp();
            var results = reference.RunWithDimensions(inputs, cancellation, out dimensions);
            long first = Stopwatch.GetTimestamp() - start;
            if (ObservedTarget != owner.Target || owner.Target.Processor != Processor.Cpu)
                throw new InvalidDataException("A verified CPU execution is required.");
            owner.Record(region, inputs, results, dimensions, reference, prepare, first, cancellation);
            return results;
        }
    }

    private void Record(TensorRegion region, IReadOnlyList<byte[]> inputs, ImmutableArray<byte[]> expected,
        ImmutableArray<ImmutableArray<long>> shapes, ICompiledRegion reference, long prepare, long first,
        CancellationToken cancellation)
    {
        collect(region, Target, "Reference", Digest(expected), shapes);
        if (observe != null)
            observe(RegionTimings.Measure(reference, Target, region, inputs, expected, shapes, prepare, first, cancellation));
        foreach (var backend in targets)
        {
            cancellation.ThrowIfCancellationRequested();
            ExecutionTarget target = backend.Target;
            if (!TrainingPhasePolicy.AllowsRegion(backend, region.Phase))
            {
                collect(region, target, nameof(RegionOutcome.UnsupportedPhase), "", shapes);
                continue;
            }
            if (region.HasVariableOutputs && (!backend.SupportsVariableOutputs || expected.All(x => x.Length == 0)))
            {
                collect(region, target, nameof(RegionOutcome.PlacementNotVerified), "", shapes);
                continue;
            }

            ICompiledRegion executable;
            long start = Stopwatch.GetTimestamp();
            try { executable = backend.Compile(region, cancellation); }
            catch (RegionUnavailableException ex) when (ex.Target == target)
            {
                collect(region, target, ex.Reason.ToString(), "", shapes);
                continue;
            }

            long compilation = Stopwatch.GetTimestamp() - start;
            using (executable)
            {
                start = Stopwatch.GetTimestamp();
                var actual = executable.RunWithDimensions(inputs, cancellation, out var observed);
                long elapsed = Stopwatch.GetTimestamp() - start;
                if (executable.ObservedTarget != target)
                {
                    collect(region, target, nameof(RegionOutcome.PlacementNotVerified), "", shapes);
                    continue;
                }
                bool valid = Matches(region, expected, actual, shapes, observed);
                collect(region, target, valid ? "Verified" : "Mismatch", Digest(actual), shapes);
                if (valid && observe != null)
                    observe(RegionTimings.Measure(executable, target, region, inputs, expected, shapes,
                        compilation, elapsed, cancellation));
            }
        }
    }

    internal static bool Matches(TensorRegion region, ImmutableArray<byte[]> expected, ImmutableArray<byte[]> actual,
        ImmutableArray<ImmutableArray<long>> shapes, ImmutableArray<ImmutableArray<long>> observed)
    {
        bool valid = actual.Length == expected.Length && actual.Length == region.Outputs.Length &&
            shapes.Length == observed.Length && (shapes.IsEmpty || shapes.Length == actual.Length);
        for (int i = 0; valid && i < actual.Length; ++i)
            valid = (shapes.IsEmpty || shapes[i].AsSpan().SequenceEqual(observed[i].AsSpan())) &&
                Agrees(region.Values[region.Outputs[i]], expected[i], actual[i]);
        return valid;
    }

    internal static bool Agrees(TensorSpec type, ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        if (expected.Length != actual.Length || (type.VariableAxis == null
            ? expected.Length != type.Bytes : expected.Length > type.Bytes)) return false;
        if (type.Type != ScalarType.Float32) return expected.SequenceEqual(actual);
        var reference = MemoryMarshal.Cast<byte, float>(expected);
        var observed = MemoryMarshal.Cast<byte, float>(actual);
        for (int i = 0; i < reference.Length; ++i)
        {
            float a = reference[i], b = observed[i];
            if (a == b || float.IsNaN(a) && float.IsNaN(b)) continue;
            if (!float.IsFinite(a) || !float.IsFinite(b) ||
                MathF.Abs(a - b) > 5e-5f + 1e-4f * MathF.Abs(a)) return false;
        }
        return true;
    }

    // Types and shapes are part of the row. Preserve output order in the digest.
    private static string Digest(ImmutableArray<byte[]> outputs)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var tensor in outputs) hash.AppendData(tensor);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
