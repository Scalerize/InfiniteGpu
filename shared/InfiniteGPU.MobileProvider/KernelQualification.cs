using InfiniteGPU.ClientBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.MobileProvider;

/// <summary>Restricted to one Binder connection. The app's measurements alone never authorize an isolated UID.</summary>
internal sealed class KernelQualification(Func<string?> renderer,
    Func<KernelEvidence, CancellationToken, Task<double[]>> measure)
{
    private sealed record Measurement(KernelEvidence Evidence, DateTimeOffset CalibratedAt, double[] Rates);
    private Measurement? _last;

    // Called serially before joining, during idle renewals and immediately before validating a lease.
    // Never start hardware calibration in response to a lease.
    internal async ValueTask<PhoneResources> RestrictAsync(PhoneResources sample, ShareSettings settings,
        bool idle, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var host = sample.Offer(settings);
        if (!host.AutomaticOnnx || sample.Acceleration == null || sample.Calibration?.CalibratedAt is not { } at)
        {
            _last = null;
            return sample with { Acceleration = null };
        }
        var limits = new KernelLimits(1, host.Engines?.GpuVerified == true, host.NpuVerified);
        var request = KernelEvidence.For(limits, sample.Acceleration, renderer());
        if (_last == null || at != _last.CalibratedAt || request.VulkanRenderer != _last.Evidence.VulkanRenderer ||
            !request.Targets.AsSpan().SequenceEqual(_last.Evidence.Targets))
        {
            // A lease can invalidate a stale profile, but only an idle connection may replace it.
            _last = null;
            if (!idle) return sample with { Acceleration = null };
            request.Validate(limits);
            var measured = await measure(request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (measured.Length != request.Targets.Length || measured.Any(KernelWire.InvalidRate))
                throw new InvalidDataException();
            _last = new(request, at, measured);
        }
        var targets = _last.Evidence.Targets;
        var rates = _last.Rates;
        var permitted = targets.Where((_, i) => rates[i] > 0).ToArray();
        double? Best(Processor type) => targets.Select((target, i) => target.Processor == type && rates[i] > 0
            ? (double?)rates[i] : null).Max();
        var gpu = Best(Processor.Gpu);
        var npu = Best(Processor.Npu);
        return sample with
        {
            Acceleration = permitted.Length > 0 ? sample.Acceleration.Restrict(permitted) : null,
            Calibration = sample.Calibration! with { GpuGflops = gpu, NpuGflops = npu, NpuVerified = npu.HasValue }
        };
    }
}
