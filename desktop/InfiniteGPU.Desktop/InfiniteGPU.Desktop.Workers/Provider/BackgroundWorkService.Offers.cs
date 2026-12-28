using System;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

public sealed partial class BackgroundWorkService
{
    private readonly ProviderSlot _hardwareSlot = new();

    private async Task<ProviderOffer> PublishOfferAsync(ITaskHub hub, ProviderOffer? published,
        CancellationToken cancellationToken)
    {
        var preference = _preferences;
        var access = SharingStatus;
        bool Current() => access.SignedIn && access.Generation == SharingStatus.Generation &&
            ReferenceEquals(preference, _preferences) && SharingAccountReady;
        if (!Current()) throw new OperationCanceledException(cancellationToken);
        var snapshot = await _hardwareMetricsService.CollectOfferAsync(preference.Accelerators, cancellationToken)
            .ConfigureAwait(false);
        var cpuInfo = snapshot.Cpu;
        var gpuInfo = snapshot.Gpu;
        var npuInfo = snapshot.Npu;
        var memoryInfo = snapshot.Memory;
        var storageInfo = snapshot.Storage;
        var networkInfo = snapshot.Network;

        long ramLimit = Math.Min(_settings.SharingMemoryBytes, GigabytesToBytes(memoryInfo?.TotalGb));
        var gpuBudget = GpuSharingBudget.From(gpuInfo, ramLimit);
        long freeVideo = gpuBudget.Available(gpuInfo);
        bool gpuReady = preference.Accelerators && _onnxRuntimeService.IsGpuReady && gpuInfo.Gflops > 0 && freeVideo > 0 &&
            gpuInfo.AdapterLuid.HasValue && gpuInfo.AdapterLuid == _onnxRuntimeService.SelectedGpuLuid;
#if WINDOWS
        npuInfo = await _onnxRuntimeService.VerifyNpuAsync(preference.Accelerators ? npuInfo : null,
            Math.Min(ramLimit, SharedMemory(memoryInfo?.AvailableGb)), cancellationToken).ConfigureAwait(false);
        if (!Current()) throw new OperationCanceledException(cancellationToken);
        // An isolated worker can pass QDQ without having an FP32 rate.
        bool npuReady = npuInfo != null;
#else
        bool npuReady = false;
#endif
#if WINDOWS || ISOLATE_ONNX
        var kernel = Isolation.InferenceProcess.HasCpuExtension ? KernelRuntimeDto.Current : null;
#else
        var kernel = KernelRuntimeDto.Current;
#endif
        var language = _language.Enabled;
        var pipelines = OperatingSystem.IsWindows() && AppContainerWorker.PipelinesAvailable && _language.MemoryBytes > 0;
        var engines = new WorkerEngineProfileDto(WorkerEngineProfileDto.Revision)
        {
            OnnxInference = kernel == KernelRuntimeDto.Current,
            OnnxTraining = kernel == KernelRuntimeDto.Current && Training.TrainingProcess.Available,
            LoraTraining = language,
            ProjectionTimings = language && kernel != null && cpuInfo.Gflops > 0 && gpuReady && freeVideo >= 64L << 20
                ? _language.ProjectionTimings(gpuInfo.AdapterLuid) : null,
            GpuVerified = gpuReady,
            UnifiedMemory = gpuReady && gpuBudget.Unified,
            AcceleratorsAllowed = preference.Accelerators,
            Limits = new(ramLimit, gpuReady ? gpuBudget.Capacity : 0,
                Math.Min((long)preference.CacheGiB << 30, GigabytesToBytes(storageInfo?.TotalGb)), null)
        };
        var hardwareCapabilities = new HardwareCapabilitiesDto
        {
            DeviceKind = ClientDeviceKind.Desktop,
            PersonalOnly = !access.Enabled,
            OperatingSystem = DeviceOperatingSystem.Windows,
            Measurements = snapshot.Measurements(preference.Accelerators),
            ProtocolVersion = HardwareCapabilitiesDto.ProfileProtocol,
            Engines = engines,
            KernelRuntime = kernel,
            LogicalRegionPhases = engines.OnnxTraining,
#if WINDOWS || ISOLATE_ONNX
            RegionRelease = true,
#endif
            AutomaticOnnx = kernel != null && cpuInfo.Gflops > 0 &&
                (gpuReady || npuReady && npuInfo!.Gflops > 0),
            MinimumGrossHourly = preference.MinimumGrossHourly,
            SupportsPipelines = pipelines,
            DirectActivations = pipelines && DirectActivationsEnabled,
            DirectLanguage = language && DirectActivationsEnabled,
            PipelineRuntime = pipelines ? Compute.Hub.PipelineBundle.Runtime : null,
            SupportsLanguage = language,
            LanguageMemoryBytes = _language.MemoryBytes,
            LanguageCacheBytes = _language.CacheBytes,
            MemoryBandwidthGBps = language ? _language.BandwidthGBps : null,
            CpuEstimatedTops = cpuInfo.Gflops / 1000,
            GpuEstimatedTops = gpuReady ? gpuInfo.Gflops / 1000 : null,
            NpuEstimatedTops = npuReady ? npuInfo!.Gflops / 1000 : null,
            CpuCoreCount = Math.Min(cpuInfo.Cores, _settings.SharingThreads),
            TotalRamBytes = GigabytesToBytes(memoryInfo?.TotalGb),
            AvailableRamBytes = SharedMemory(memoryInfo?.AvailableGb),
            GpuName = gpuReady ? gpuInfo.Name : null,
            GpuVendor = gpuReady ? gpuInfo.Vendor : null,
            TotalVideoMemoryBytes = gpuReady ? gpuBudget.Capacity : 0,
            AvailableVideoMemoryBytes = gpuReady ? freeVideo : 0,
            NpuName = npuReady ? npuInfo!.Name : null,
            NpuVerified = npuReady,
            TotalDiskBytes = GigabytesToBytes(storageInfo?.TotalGb),
            AvailableDiskBytes = SharedDisk(storageInfo?.FreeGb),
            NetworkDownloadMbps = networkInfo?.DownlinkMbps,
            NetworkUploadMbps = networkInfo?.UplinkMbps,
            NetworkLatencyMs = networkInfo?.LatencyMs,
            ExecutionProvider = !engines.OnnxInference ? "cpu" : gpuReady ? "gpu" : npuReady ? "npu" : "cpu",
            MaxConcurrentTasks = 1,
            ActiveTaskCount = 0,
            MeasuredAtUtc = DateTime.UtcNow
        };

        var offer = new ProviderOffer(hardwareCapabilities, gpuReady ? gpuInfo.AdapterLuid : null);
        // A short probe budget may be exhausted under load. Finish only on an
        // idle capacity refresh and only while the same hardware grant is current.
        bool resume = _onnxRuntimeService.CanContinueCalibration(TimeSpan.FromMinutes(1)) &&
            !offer.NeedsRegistration(published);
        await offer.PublishAsync(hub, resume ? null : published, Current, QualifyAsync, cancellationToken)
            .ConfigureAwait(false);
        _language.ConfigureAdapter(offer.AdapterLuid, freeVideo, cpuInfo.Gflops, gpuInfo.Gflops);
        _adapters = new(gpuReady ? gpuBudget : default, npuReady);
        return offer;

        async Task<HardwareCapabilitiesDto> QualifyAsync(HardwareCapabilitiesDto profile, CancellationToken ct)
        {
            // An idle compiled session must not survive replacement of its adapter or driver.
            if (published != null && (published.Profile.Engines?.GpuVerified == true || published.Profile.NpuVerified ||
                profile.Engines?.GpuVerified == true || profile.NpuVerified))
                _onnxRuntimeService.ReleaseCachedSession();
            return await _onnxRuntimeService.QualifyOnnxAsync(profile, ct, resume).ConfigureAwait(false);
        }
    }
}
