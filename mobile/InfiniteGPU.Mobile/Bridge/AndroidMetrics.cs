using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Mobile.Diagnostics.Vulkan;
using InfiniteGPU.MobileProvider;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Local inventory. A renderer name never implies worker eligibility, throughput or dedicated VRAM.</summary>
internal static class AndroidMetrics
{
    private static readonly GpuDiscovery Graphics = new(ReadBudget, VulkanProbe.IdentifyAsync);
    private static readonly PhoneCalibrationCache Calibration =
        new(() => ReadBudget().PermitsProbe, allowed => Targets().Create(allowed), TimeSpan.FromSeconds(12));

    internal static DeviceMeasurementsDto? Cached => Calibration.Completed?.Summary;

    internal static PhoneAcceleration? Provider(Func<bool> ready)
    {
        if (Calibration.Completed is not { Proven.Length: > 0 } sample) return null;
        return Provider(new KernelEvidence(sample.Proven, sample.VulkanRenderer), ready);
    }

    internal static string? VerifiedRenderer => Calibration.Completed?.VulkanRenderer;

    internal static PhoneAcceleration? Provider(KernelEvidence evidence, Func<bool> ready)
    {
        if (evidence.Targets.Length == 0) return null;
        return new PhoneAcceleration(evidence.Targets, (region, allowed) =>
            Targets().Create(allowed, evidence.Targets, evidence.VulkanRenderer, region), ready);
    }

    internal static Task<PhoneCalibration> ReadAsync(CancellationToken ct, bool detailed = false) => Task.Run(async () =>
    {
        const double gib = 1024d * 1024d * 1024d;
        string? renderer = await Graphics.ReadAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var sample = await Calibration.ReadAsync(renderer, TimeSpan.FromSeconds(detailed ? 13 : 2), ct,
            includeMatrixChain: detailed).ConfigureAwait(false);
        var context = Android.App.Application.Context;
        var manager = context.GetSystemService(Context.ActivityService) as ActivityManager
            ?? throw new InvalidOperationException("Android memory information unavailable.");
        using var memory = new ActivityManager.MemoryInfo();
        manager.GetMemoryInfo(memory);
        using var directory = context.FilesDir;
        using var disk = directory?.AbsolutePath is { } path ? new StatFs(path) : null;
        return sample with
        {
            Summary = sample.Summary with
            {
                Timestamp = DateTimeOffset.UtcNow, CpuCores = System.Environment.ProcessorCount,
                MemoryTotalGb = memory.TotalMem / gib, MemoryAvailableGb = memory.AvailMem / gib,
                StorageTotalGb = disk?.TotalBytes / gib, StorageFreeGb = disk?.AvailableBytes / gib,
                GpuName = sample.GpuName ?? renderer
            }
        };
    }, ct);

    private static AndroidExecutionTargets Targets()
    {
        using var info = Android.App.Application.Context.ApplicationInfo;
        return info == null ? default : AndroidExecutionTargets.FromInstaller(info.NativeLibraryDir,
            (info.Flags & ApplicationInfoFlags.ExtractNativeLibs) != 0, (int)Build.VERSION.SdkInt);
    }

    internal static GpuProbeBudget ReadBudget() =>
        ReadBudget(Android.App.Application.Context.GetSystemService(Context.BatteryService) as BatteryManager);

    internal static GpuProbeBudget ReadBudget(BatteryManager? battery)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29)) return default;
        var context = Android.App.Application.Context;
        // System services are shared by the application context and concurrent policy checks.
        var manager = context.GetSystemService(Context.ActivityService) as ActivityManager;
        var power = context.GetSystemService(Context.PowerService) as PowerManager;
        var screen = context.GetSystemService(Context.KeyguardService) as KeyguardManager;
        if (manager == null || battery == null || power == null || screen == null) return default;
        using var process = new ActivityManager.RunningAppProcessInfo();
        ActivityManager.GetMyMemoryState(process);
        using var memory = new ActivityManager.MemoryInfo();
        manager.GetMemoryInfo(memory);
        return new(memory.TotalMem, memory.AvailMem, memory.Threshold, memory.LowMemory,
            battery.GetIntProperty((int)BatteryProperty.Capacity), power.IsPowerSaveMode,
            power.CurrentThermalStatus is ThermalStatus.None or ThermalStatus.Light,
            process.Importance == Importance.Foreground, power.IsInteractive && !screen.IsDeviceLocked);
    }
}
