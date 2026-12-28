using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
#if DIRECTX
using InfiniteGPU.DirectX;
using InfiniteGPU.Runtime;
using static TorchSharp.torch;
#endif

namespace InfiniteGPU.Node;

/// <summary>Local policy only. The assignment never selects a graphics adapter or its budget.</summary>
internal sealed class ProjectionRuntime(IFrozenLinearDevice device, Func<ProjectionUsage> report, IDisposable owner)
    : IPipelineProjection
{
    public IFrozenLinearDevice Device => device;
    public ProjectionUsage Usage => report();

    public void Dispose() => owner.Dispose();

    internal static ProjectionRuntime? Open(ComputeOptions options, DecoderConfig model, Workload job, long stageBytes,
        CancellationToken ct, Action<ProjectionTimingsDto>? measured = null)
    {
        if (options.ProjectionDevice is "cpu" or "cuda" || job.StreamWeights) return null;
        long budget = ProcessBudget.ProjectionBytes(options.MemoryCeilingMiB * 1048576L, stageBytes,
            options.DirectXMiB * 1048576L);
        return OpenCore(options.ProjectionDevice == "auto", options.DirectXLuid, budget, job.WeightBytes,
            model.HiddenSize, job.ChunkTokens, job.Training, job.Frames, ct, measured);
    }

    internal static ProjectionRuntime? OpenPipeline(ProjectionAdapter adapter, long processLimit, long workspace,
        int width, CancellationToken ct)
    {
        if (workspace <= 0 || workspace > processLimit || adapter.BudgetBytes <= 0) return null;
        // The reservation already includes a CPU matrix workspace. Only replace that part of the budget.
        // ModelWeights widens dense weights to FP32. Count the full upload on one-off pipelines.
        long budget = ProcessBudget.ProjectionBytes(processLimit, processLimit - workspace, adapter.BudgetBytes);
        return OpenCore(adapter.Automatic, adapter.Luid, budget, 4, width, 128, false, 1, ct);
    }

    private static ProjectionRuntime? OpenCore(bool automatic, long? luid, long budget, int weightBytes,
        int width, int rows, bool training, int reuse, CancellationToken ct, Action<ProjectionTimingsDto>? measured = null)
    {
        ct.ThrowIfCancellationRequested();
        if (budget < 1L << 20 || automatic && budget < ProjectionCalibration.ProbeBytes) return null;
#if DIRECTX
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            try
            {
                ProjectionCalibration? calibration = null;
                if (automatic)
                {
                    using var probe = DirectXProjection.Open(luid, ProjectionCalibration.ProbeBytes, minWeightElements: 1);
                    calibration = ProjectionCalibration.Measure(probe, new(Processor.Gpu, "DirectX12"), budget,
                        weightBytes == 2 ? ScalarType.BFloat16 : ScalarType.Float32, width, rows, training, reuse, ct);
                    if (!calibration.Useful)
                    {
                        if (measured != null && calibration.Timings() is { } cpu) measured(cpu);
                        return null;
                    }
                }
                // Synthetic data, GPU storage and call counters belong exclusively to the probe.
                var runtime = Wrap(calibration == null ? DirectXProjection.Open(luid, budget)
                    : DirectXProjection.Open(luid, budget, minWeightElements: 1), calibration);
                if (measured != null && calibration?.Timings() is { } timing) measured(timing);
                return runtime;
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
    private static ProjectionRuntime Wrap(DirectXProjection dx, ProjectionCalibration? calibration) =>
        new(calibration?.Bind(dx) ?? dx, () => new(dx.ForwardCalls, dx.BackwardCalls, dx.MatrixBytes,
            dx.ReservedBytes, dx.Failure != null), dx);
#endif
}
