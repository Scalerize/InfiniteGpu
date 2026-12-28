using System.Diagnostics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Dashboard FP32 throughput. Includes transfers, excludes compilation and two warm-ups.</summary>
public static class MatrixCalibration
{
    public const int Dimension = 384;
    private const int Elements = Dimension * Dimension;
    private static readonly TensorRegion Matrix = new([new(ScalarType.Float32, [Dimension, Dimension])],
        [new(new TensorOperation(OperationKind.MatMul), [0, 0])], [1], 2 * Elements * sizeof(float));

    public static double? Measure(IRegionBackend backend, Func<bool> allowed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!allowed()) return null;
        try
        {
            using var compiled = backend.Compile(Matrix, ct);
            byte[][] inputs = [new byte[Elements * sizeof(float)]];
            MemoryMarshal.Cast<byte, float>(inputs[0]).Fill(0.125f);
            return Measure(() =>
            {
                if (!allowed()) return false;
                var outputs = compiled.Run(inputs, ct);
                return compiled.ObservedTarget == backend.Target && backend.Target.Processor != Processor.Unverified &&
                    outputs.Length == 1 && outputs[0].Length == Elements * sizeof(float) &&
                    !MemoryMarshal.Cast<byte, float>(outputs[0]).ContainsAnyExcept(Dimension / 64f);
            }, ct);
        }
        catch (Exception ex) when (ex is RegionUnavailableException or NotSupportedException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    public static double? Measure(Func<bool> checkedRun, CancellationToken ct)
    {
        Span<long> durations = stackalloc long[7];
        for (int pass = -2; pass < durations.Length; pass++)
        {
            ct.ThrowIfCancellationRequested();
            long start = Stopwatch.GetTimestamp();
            if (!checkedRun()) return null;
            if (pass >= 0) durations[pass] = Stopwatch.GetTimestamp() - start;
        }
        ct.ThrowIfCancellationRequested();
        durations.Sort();
        long median = durations[durations.Length / 2];
        return median > 0 ? 2d * Elements * Dimension / median * Stopwatch.Frequency / 1e9 : null;
    }
}
