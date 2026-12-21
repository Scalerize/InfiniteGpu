using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using InfiniteGPU.Desktop.Services.Inference;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Short, checked FP32 MatMul measurement including each host-to-device and result copy.</summary>
internal static class ComputeCalibration
{
    internal const int Dimension = 384;
    internal static double? Measure(int? adapter, CancellationToken ct, uint? expectedVendor = null)
    {
        if (adapter is < 0) return null;
        try
        {
            var model = InferenceDevices.ProbeModel(Dimension);
            using var session = adapter.HasValue ? InferenceDevices.CreateGpu(model, adapter.Value)
                : InferenceDevices.CreateCpu(model);
            if (adapter.HasValue && !InferenceDevices.HasGpuPlacement(session, expectedVendor)) return null;
            var buffer = GC.AllocateUninitializedArray<float>(Dimension * Dimension);
            buffer.AsSpan().Fill(0.125f);
            var input = new DenseTensor<float>(buffer, [Dimension, Dimension]);
            var args = new[] { NamedOnnxValue.CreateFromTensor("x", input) };
            Span<long> durations = stackalloc long[7];
            for (int i = -2; i < durations.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                long start = Stopwatch.GetTimestamp();
                using var results = session.Run(args);
                var y = results.Single().AsTensor<float>();
                if (y is null || y.Length != buffer.Length || y[0, 0] != Dimension / 64f ||
                    y[Dimension - 1, Dimension - 1] != Dimension / 64f) return null;
                if (i >= 0) durations[i] = Stopwatch.GetTimestamp() - start;
            }
            durations.Sort();
            long ticks = durations[durations.Length / 2];
            return ticks > 0 ? 2d * Dimension * Dimension * Dimension / ticks * Stopwatch.Frequency / 1e9 : null;
        }
        catch (Exception ex) when (InferenceDevices.IsDeviceError(ex) || ex is InvalidOperationException or
            TypeInitializationException or ArgumentException) { return null; }
    }
}
