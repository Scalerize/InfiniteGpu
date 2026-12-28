using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.MobileProvider;

public sealed record PhoneCapacity(int RamGiB, int CacheGiB, int Threads)
{
    public bool Ready => RamGiB >= 1 && CacheGiB >= 1;
}

public sealed record PhoneResources(long TotalRam, long AvailableRam, long MemoryThreshold, long TotalDisk,
    long AvailableDisk, int Cores, int Battery, bool Charging, bool PowerSaving, bool HostEligible,
    bool Cool, bool Wifi, bool LowMemory, DeviceMeasurementsDto? Calibration = null,
    bool SharingAllowed = false, bool Idle = false, PhoneAcceleration? Acceleration = null)
{
    internal const long GiB = 1L << 30;
    internal bool BatteryLow { get; init; }
    internal PhoneDirectPath DirectPath { get; init; }

    public PhoneCapacity Capacity
    {
        get
        {
            long ram = LowMemory || MemoryThreshold is <= 0 or > long.MaxValue / 2 || AvailableRam <= MemoryThreshold ||
                AvailableRam > TotalRam ? 0 : Math.Min(TotalRam / 2, (AvailableRam - MemoryThreshold) / 4 * 3);
            long disk = AvailableDisk > TotalDisk || AvailableDisk <= 0 ? 0 : AvailableDisk / 5 * 3;
            return new((int)Math.Clamp(ram / GiB, 0, 8), (int)Math.Clamp(disk / GiB, 0, 32),
                Math.Clamp(Math.Min(Cores, Environment.ProcessorCount) - 1, 1, 4));
        }
    }

    // Never infer that a different app is idle simply because this app stopped receiving input.
    public static bool CanRun(bool serviceActive, bool? interactive, bool appVisible, bool unlocked) =>
        serviceActive && (interactive is false || (interactive is true && appVisible && unlocked));

    // Android can report both Wi-Fi and cellular transports on the same default network.
    public static bool CanShareNetwork(bool wifi, bool cellular, bool validated, bool unmetered) =>
        wifi && !cellular && validated && unmetered;

    public string? Suspension =>
        !HostEligible ? "background" :
        !Cool ? "temperature" :
        Battery is < 25 or > 100 || BatteryLow || PowerSaving ? "battery" :
        !Charging ? "charging" :
        !Wifi ? "network" :
        !Idle ? "activity" :
        !Capacity.Ready || PhoneKernel.Draining ? "capacity" : null;

    internal static void Validate(ShareSettings settings)
    {
        if (settings.RamGiB > 8 || settings.CacheGiB > 32 || settings.Threads > 4)
            throw new BridgeException(BridgeError.InvalidMessage);
        new ShareRequest(true, 1, settings).Validate(1, 8, 32, 4);
    }

    public HardwareCapabilitiesDto Offer(ShareSettings settings, TransferSnapshot network = default)
    {
        Validate(settings);
        if (!SharingAllowed || Suspension != null) throw new InvalidOperationException("Sharing is suspended.");
        static double? Tops(double? value) => value is > 0 && double.IsFinite(value.Value) ? value.Value / 1000 : null;
        var evidence = Calibration is { MetricsVersion: 2, CalibratedAt: not null } ? Calibration : null;
        var cpu = Tops(evidence?.CpuGflops);
        bool consent = settings.Accelerators && cpu > 0;
        bool gpu = consent && Acceleration?.Verified(Processor.Gpu) == true &&
            Tops(evidence?.GpuGflops) > 0 && !string.IsNullOrWhiteSpace(evidence?.GpuName);
        bool npu = consent && Acceleration?.Verified(Processor.Npu) == true &&
            Tops(evidence?.NpuGflops) > 0 && evidence?.NpuVerified == true && !string.IsNullOrWhiteSpace(evidence.NpuName);
        // Unified memory is a slice of the RAM allowance, never additional dedicated VRAM.
        long shared = gpu ? PhoneAcceleration.SharedBudget : 0;
        var limits = new WorkerResourceLimitsDto(settings.RamGiB * GiB, shared, settings.CacheGiB * GiB, null);
        return new()
        {
            DeviceKind = ClientDeviceKind.Phone, OperatingSystem = DeviceOperatingSystem.Android,
            ProtocolVersion = HardwareCapabilitiesDto.ProfileProtocol,
            Engines = new WorkerEngineProfileDto(WorkerEngineProfileDto.Revision)
            {
                PortableRegions = true, UnifiedMemory = true, AcceleratorsAllowed = gpu || npu,
                GpuVerified = gpu, Limits = limits
            },
            AutomaticOnnx = gpu || npu, ExecutionProvider = gpu ? "gpu" : npu ? "npu" : "cpu",
            DirectRegions = settings.Direct && DirectPath.Available && PhoneDirect.Available,
            TotalVideoMemoryBytes = shared, AvailableVideoMemoryBytes = shared,
            CpuEstimatedTops = cpu, GpuName = gpu ? evidence!.GpuName : null,
            GpuEstimatedTops = gpu ? Tops(evidence!.GpuGflops) : null,
            NpuVerified = npu, NpuName = npu ? evidence!.NpuName : null,
            NpuEstimatedTops = npu ? Tops(evidence!.NpuGflops) : null,
            MinimumGrossHourly = settings.MinimumGrossHourly,
            CpuCoreCount = Math.Min(Capacity.Threads, settings.Threads), TotalRamBytes = TotalRam,
            AvailableRamBytes = Math.Min(limits.RamBytes, Capacity.RamGiB * GiB),
            TotalDiskBytes = TotalDisk, AvailableDiskBytes = Math.Min(limits.DiskBytes, Capacity.CacheGiB * GiB),
            NetworkDownloadMbps = network.DownloadMbps, NetworkUploadMbps = network.UploadMbps,
            Measurements = network.ApplyTo(Calibration ?? new DeviceMeasurementsDto()) with
            {
                MetricsVersion = 2, Timestamp = DateTimeOffset.UtcNow, CpuCores = Cores,
                MemoryTotalGb = (double)TotalRam / GiB, MemoryAvailableGb = (double)AvailableRam / GiB,
                StorageTotalGb = (double)TotalDisk / GiB, StorageFreeGb = (double)AvailableDisk / GiB
            }
        };
    }
}

public sealed record PhoneSharingStatus(bool SignedIn, bool Enabled, bool Connected, int CompletedLastHour,
    long Generation, bool FirstSetup, PhoneCapacity Capacity, int RamGiB, int CacheGiB, int Threads,
    bool Direct, bool Accelerators, decimal MinimumGrossHourly, string? SuspensionReason, bool SharingAllowed)
{
    public bool Configured => true;
}
