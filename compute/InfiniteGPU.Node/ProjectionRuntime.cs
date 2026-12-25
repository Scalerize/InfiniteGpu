using System.Diagnostics;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
#if DIRECTX
using InfiniteGPU.DirectX;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;
#endif

namespace InfiniteGPU.Node;

/// <summary>Local policy only. The assignment never selects a graphics adapter or its budget.</summary>
internal sealed class ProjectionRuntime(IFrozenLinearDevice device, Func<ProjectionUsage> report) : IDisposable
{
    internal IFrozenLinearDevice Device => device;
    internal ProjectionUsage Usage => report();

    public void Dispose() => (device as IDisposable)?.Dispose();

    internal static ProjectionRuntime? Open(ComputeOptions options, DecoderConfig model, Workload job, long stageBytes)
    {
        if (options.ProjectionDevice is "cpu" or "cuda" || job.StreamWeights) return null;
        bool automatic = options.ProjectionDevice == "auto";
#if DIRECTX
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            try
            {
                long budget = ProcessBudget.ProjectionBytes(options.MemoryCeilingMiB * 1048576L, stageBytes,
                    options.DirectXMiB * 1048576L);
                // GPU projection is optional. Leave the local process ceiling intact even
                // when the assigned CPU stage uses almost all of the advertised memory.
                if (budget < 1L << 20) return null;
                if (automatic)
                {
                    if (budget < 32L << 20) return null;
                    using var probe = DirectXProjection.Open(options.DirectXLuid, Math.Min(32L << 20, budget));
                    if (!Faster(probe, model, job)) return null;
                }
                // Do not debit calibration buffers or callbacks to a model.
                return Wrap(DirectXProjection.Open(options.DirectXLuid, budget));
            }
            catch (Exception ex) when (automatic && ex is not OutOfMemoryException and not OperationCanceledException)
            {
                return null;
            }
        }
#endif
        if (!automatic) throw new PlatformNotSupportedException("Hardware DirectX 12 on Windows x64 is required.");
        return null;
    }

#if DIRECTX
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.19041")]
    private static ProjectionRuntime Wrap(DirectXProjection dx) =>
        new(dx, () => new(dx.ForwardCalls, dx.BackwardCalls, dx.MatrixBytes,
            dx.ReservedBytes, dx.Failure != null));

    private static bool Faster(IFrozenLinearDevice gpu, DecoderConfig model, Workload job)
    {
        // Copies, conversion, dispatch and read-back all count. No random generator state is consumed.
        using var scope = NewDisposeScope();
        using var noGrad = no_grad();
        int width = Math.Clamp(model.HiddenSize, 512, 2048);
        var dtype = job.WeightBytes == 2 ? ScalarType.BFloat16 : ScalarType.Float32;
        var weight = arange(width * width, dtype: ScalarType.Float32).view(width, width)
            .mul_(0.03125).sin_().mul_(0.01).to_type(dtype);
        double cpu = 0, dx = 0;
        int rows = Math.Min(32, job.ChunkTokens);
        if (!Measure(rows, false, 1)) return false;
        if (job.Training)
        {
            if (!Measure(rows, true, 1)) return false;
        }
        else if (rows > 1 && !Measure(1, false, 4)) return false;
        return dx > 0 && dx < cpu * 0.85;

        bool Measure(int count, bool backward, int scale)
        {
            var input = arange(count * width, dtype: ScalarType.Float32).view(count, width)
                .mul_(0.17).cos_().to_type(dtype);
            Tensor Reference() => backward ? input.mm(weight) : F.linear(input, weight);
            bool TryCompute(out Tensor value) => backward
                ? gpu.TryBackward(input, weight, out value)
                : gpu.TryForward(input, weight, out value);
            if (!TryCompute(out var sample) ||
                !sample.allclose(Reference(), 0.01, dtype == ScalarType.BFloat16 ? 0.002 : 0.00005)) return false;
            Span<long> left = stackalloc long[3];
            Span<long> right = stackalloc long[3];
            for (int i = 0; i < left.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                using var baseline = Reference();
                left[i] = Stopwatch.GetTimestamp() - start;
                start = Stopwatch.GetTimestamp();
                if (!TryCompute(out var actual)) return false;
                right[i] = Stopwatch.GetTimestamp() - start;
                actual.Dispose();
            }
            left.Sort();
            right.Sort();
            cpu += scale * left[1];
            dx += scale * right[1];
            return true;
        }
    }
#endif
}
