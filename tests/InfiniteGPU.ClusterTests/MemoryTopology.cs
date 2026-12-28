using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.ClusterTests;

internal static class MemoryTopology
{
    internal static void Verify()
    {
        VerifyLease();
        const long gib = 1L << 30;
        const long limit = 3 * gib;
        const ulong local = 8UL << 30;
        var gpu = new GpuInfosDto(AdapterIndex: 0, AdapterLuid: 7);
        var dedicated = WindowsAdapter.WithBudgets(gpu, local, 2UL << 30, 4UL << 30);
        var separate = GpuSharingBudget.From(dedicated, limit);
        Check(!separate.Unified && separate.Capacity == 8 * gib && separate.Available(dedicated) == 6 * gib);
        foreach (ulong? other in new ulong?[] { 0, null })
        {
            var sample = WindowsAdapter.WithBudgets(gpu, local, 2UL << 30, other);
            var shared = GpuSharingBudget.From(sample, limit);
            Check(shared.Unified && shared.Capacity == limit && shared.Available(sample) == limit);
            Check(shared.Available(sample with { AvailableGb = .25 }) == (gib >> 2));
            Check(shared.Available(dedicated) == limit && separate.Available(sample) == 0);
            Check(shared.Available(sample with { AdapterLuid = 8 }) == 0);
        }
        Check(separate.Available(dedicated with { AdapterLuid = 9 }) == 0);
        Check(separate.Available(dedicated with { BudgetGb = 16, AvailableGb = 15 }) == separate.Capacity);
        Check(separate.Available(WindowsAdapter.WithBudgets(gpu, local, local + 1, local)) == 0);
        Check(separate.Available(dedicated with { AvailableGb = double.NaN }) == 0);
        Check(GpuSharingBudget.From(dedicated with { AdapterLuid = null }, limit).Capacity == 0);
        Check(GpuSharingBudget.From(dedicated with { BudgetGb = double.PositiveInfinity }, limit).Capacity == 0);
        Check(GpuSharingBudget.From(dedicated, 0).Capacity == 0);
        Console.WriteLine("PASS synthetic DXGI shared, discrete and unknown budgets, bounded refresh and adapter replacement.");

        int sharedCount = 0, discreteCount = 0;
        foreach (var adapter in WindowsAdapter.Enumerate(-2))
        {
            if (adapter.Info.BudgetGb is not > 0) continue;
            var current = WindowsAdapter.Read(adapter) ?? throw new InvalidDataException("A hardware adapter changed.");
            var reservation = GpuSharingBudget.From(adapter.Info, limit);
            var free = reservation.Available(current);
            Check(reservation.Capacity > 0 && free >= 0 && free <= reservation.Capacity);
            if (reservation.Unified)
            {
                Check(reservation.Capacity <= limit);
                sharedCount++;
            }
            else discreteCount++;
        }
        Console.WriteLine($"PASS DXGI budget enumeration, shared or unknown={sharedCount}, separate={discreteCount}.");

        static void Check(bool valid)
        {
            if (!valid) throw new InvalidDataException("Incorrect DXGI sharing budget.");
        }
    }

    private static void VerifyLease()
    {
        const long gib = 1L << 30;
        const long minimum = 2 * gib;
        const long withDriver = minimum + 2 * OnnxMemory.AcceleratorOverhead;
        static SubtaskDto Job(bool gpu = false, bool npu = false, string mode = "inference") => new()
        {
            TaskType = TaskType.Inference,
            ExecutionSpec = new() { RunMode = mode },
            ExecutionState = new() { AutomaticOnnx = new(true, true) },
            ResourceRequirements = new()
            {
                RamBytes = gib, DiskBytes = gib, VideoMemoryBytes = gpu ? gib : 0,
                SafetyFactor = .5m, RequiresGpu = gpu, RequiresNpu = npu
            }
        };
        static void Denied(SubtaskDto job, long ram, long disk, long video, bool unified)
        {
            try { LeaseCapacity.Check(job, ram, disk, video, unified, false); }
            catch (InvalidOperationException) { return; }
            throw new InvalidDataException("A stale capacity was authorized.");
        }

        var automatic = Job();
        Denied(automatic, minimum - 1, minimum, minimum, false);
        Denied(automatic, minimum, minimum - 1, minimum, false);
        Denied(Job(gpu: true), minimum, minimum, minimum - 1, false);
        Denied(Job(gpu: true), minimum + minimum - 1, minimum, minimum, true);
        Denied(Job(npu: true), minimum, minimum, minimum, false);
        LeaseCapacity.Check(Job(gpu: true), minimum + minimum, minimum, minimum, true, false);
        LeaseCapacity.Check(Job(npu: true), minimum, minimum, 0, true, true);
        AutomaticOnnxDto? Optional(long ram, long video, bool unified = false, bool npu = true) =>
            LeaseCapacity.Check(automatic, ram, minimum, video, unified, npu).Automatic;
        if (Optional(withDriver, minimum) != new AutomaticOnnxDto(true, true) ||
            Optional(withDriver, minimum - 1) != new AutomaticOnnxDto(false, true) ||
            Optional(withDriver, minimum - 1, npu: false) != null ||
            Optional(withDriver - 1, minimum) != null ||
            Optional(withDriver + minimum - 1, minimum, true) != new AutomaticOnnxDto(false, true) ||
            Optional(withDriver + minimum, minimum, true) != new AutomaticOnnxDto(true, true) ||
            LeaseCapacity.Check(Job(mode: "compile"), withDriver, minimum, minimum, false, true) != default ||
            LeaseCapacity.Check(Job(mode: "language-stage"), minimum, minimum, minimum, true, true).ProjectionBytes != 0 ||
            LeaseCapacity.Check(Job(mode: "pipeline"), minimum, minimum, minimum, false, true).ProjectionBytes != gib)
            throw new InvalidDataException("The live device budget changed the CPU grant or exceeded the shared pool.");
        Console.WriteLine("PASS desktop capacity loss after grant, strict GPU and NPU, CPU compiler, optional CPU fallback and unified RAM.");
    }
}
