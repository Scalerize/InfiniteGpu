using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.DXGI;

namespace InfiniteGPU.Desktop.Services;

internal sealed record AdapterSnapshot(int Index, long Luid, uint VendorId, GpuInfosDto Info);

internal static class WindowsAdapter
{
    internal static IReadOnlyList<AdapterSnapshot> Enumerate(int preference)
    {
        if (!OperatingSystem.IsWindows() || preference is -1 or < -2 or > 63) return [];
        var adapters = new List<AdapterSnapshot>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            int first = Math.Max(preference, 0), last = preference < 0 ? 63 : preference;
            for (int index = first; index <= last; index++)
            {
                if (factory.EnumAdapters1((uint)index, out var gpu).Failure) break;
                using (gpu)
                {
                    try
                    {
                        var desc = gpu.Description1;
                        long luid = desc.Luid;
                        if ((desc.Flags & AdapterFlags.Software) != 0 || desc.VendorId is 0 or 0x1414 || luid == 0) continue;
                        var info = new GpuInfosDto(desc.Description, Vendor(desc.VendorId), AdapterIndex: index, AdapterLuid: luid);
                        adapters.Add(new(index, luid, desc.VendorId, WithBudget(gpu, info)));
                    }
                    catch (Exception ex) when (IsAdapterError(ex)) { /* Try the next physical adapter. */ }
                }
            }
        }
        catch (Exception ex) when (IsAdapterError(ex)) { /* Headless / driver unavailable. */ }
        return adapters;
    }

    // DXGI numbering can change after docking or a driver update. Never substitute the new
    // occupant of an index for an already probed or reserved device.
    internal static GpuInfosDto? Read(AdapterSnapshot selected)
    {
        var current = Enumerate(selected.Index);
        return current.Count == 1 && current[0].Luid == selected.Luid && current[0].VendorId == selected.VendorId
            ? current[0].Info : null;
    }

    private static GpuInfosDto WithBudget(IDXGIAdapter1 gpu, GpuInfosDto info)
    {
        try
        {
            using var video = gpu.QueryInterfaceOrNull<IDXGIAdapter3>();
            if (video == null) return info;
            var memory = video.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
            if (memory.Budget == 0) return info;
            ulong? system = null;
            try { system = video.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal).Budget; }
            catch (Exception ex) when (IsAdapterError(ex)) { /* Keep one conservative budget. */ }
            return WithBudgets(info, memory.Budget, memory.CurrentUsage, system);
        }
        catch (Exception error) when (IsAdapterError(error)) { return info; }
    }

    // D3D12_FEATURE_DATA_ARCHITECTURE1 documents two distinct residency budgets as evidence
    // of discrete memory. On UMA, DXGI.Local already represents physical system memory (L0).
    // https://learn.microsoft.com/windows/win32/api/d3d12/ne-d3d12-d3d12_memory_pool
    internal static GpuInfosDto WithBudgets(GpuInfosDto adapter, ulong local, ulong used, ulong? nonLocal)
    {
        const double gib = 1073741824d;
        return adapter with
        {
            BudgetGb = local / gib,
            AvailableGb = (local - Math.Min(local, used)) / gib,
            SeparateVideoBudget = local > 0 && nonLocal > 0
        };
    }

    private static bool IsAdapterError(Exception ex) => ex is SharpGenException or DllNotFoundException or
        EntryPointNotFoundException or COMException or InvalidOperationException or PlatformNotSupportedException;

    internal static string? Vendor(uint vendor) => vendor switch
    {
        0x1002 or 0x1022 => "AMD",
        0x8086 => "Intel",
        0x10DE => "NVIDIA",
        0x5143 or 0x17CB => "Qualcomm",
        _ => null
    };
}
