using System;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

/// <summary>One desktop execution slot. Do not change device selection while a lease uses it.</summary>
internal sealed class ProviderSlot
{
    private readonly SemaphoreSlim _slot = new(1, 1);

    internal IDisposable? TryEnter() => _slot.Wait(0) ? new Occupancy(_slot) : null;

    internal async ValueTask<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _slot.WaitAsync(ct).ConfigureAwait(false);
        return new Occupancy(_slot);
    }

    private sealed class Occupancy(SemaphoreSlim slot) : IDisposable
    {
        private SemaphoreSlim? _slot = slot;
        public void Dispose() => Interlocked.Exchange(ref _slot, null)?.Release();
    }
}

/// <summary>Comparison uses the measured offer before enrichment with ONNX timings. The LUID stays local.</summary>
internal sealed record ProviderOffer(HardwareCapabilitiesDto Profile, long? AdapterLuid)
{
    private WorkerEngineProfileDto? _verified;

    internal bool NeedsRegistration(ProviderOffer? published, bool ignoreProjection = false)
    {
        if (published == null || published.AdapterLuid != AdapterLuid) return true;
        var last = published.Profile;
        if (last.Measurements?.CalibratedAt != Profile.Measurements?.CalibratedAt ||
            last.Measurements?.NpuProvider != Profile.Measurements?.NpuProvider) return true;
        // ReportCapacity updates exactly these volatile fields. Other changes must invalidate
        // the dispatch profile, even a new calibration of the same model of adapter.
        var comparable = last with
        {
            Engines = ignoreProjection && last.Engines != null
                ? last.Engines with { ProjectionTimings = Profile.Engines?.ProjectionTimings } : last.Engines,
            AvailableRamBytes = Profile.AvailableRamBytes,
            AvailableVideoMemoryBytes = Profile.AvailableVideoMemoryBytes,
            AvailableDiskBytes = Profile.AvailableDiskBytes,
            NetworkDownloadMbps = Profile.NetworkDownloadMbps,
            NetworkUploadMbps = Profile.NetworkUploadMbps,
            NetworkLatencyMs = Profile.NetworkLatencyMs,
            MeasuredAtUtc = Profile.MeasuredAtUtc,
            Measurements = Profile.Measurements
        };
        return comparable != Profile;
    }

    internal async Task PublishAsync(ITaskHub hub, ProviderOffer? published, Func<bool> current,
        Func<HardwareCapabilitiesDto, CancellationToken, Task<HardwareCapabilitiesDto>> qualify, CancellationToken ct)
    {
        Check();
        if (NeedsRegistration(published))
        {
            // A native decoder observation changes ranking only. Retain the verified
            // ONNX calibration when every hardware, permission and runtime field agrees.
            var verified = published?._verified is { } retained && Profile.Engines is { } currentEngines &&
                !NeedsRegistration(published, ignoreProjection: true)
                    ? Profile with { Engines = currentEngines with
                        { OnnxTimings = retained.OnnxTimings, TrainingTimings = retained.TrainingTimings } }
                    : await qualify(Profile, ct).ConfigureAwait(false);
            Check();
            await hub.RegisterWorkerAsync(verified).ConfigureAwait(false);
            _verified = verified.Engines;
        }
        else
        {
            _verified = published?._verified;
            await hub.ReportCapacity(new AvailableCapacityDto(Profile.AvailableRamBytes, Profile.AvailableVideoMemoryBytes,
                Profile.AvailableDiskBytes, Profile.NetworkDownloadMbps, Profile.NetworkUploadMbps,
                Profile.NetworkLatencyMs) { Measurements = Profile.Measurements }).ConfigureAwait(false);
        }
        Check();

        void Check()
        {
            ct.ThrowIfCancellationRequested();
            if (!current()) throw new OperationCanceledException("The desktop sharing session changed.", ct);
        }
    }
}
