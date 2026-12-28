namespace InfiniteGPU.Desktop.Services;

/// <summary>Bind the advertised memory topology and ceiling to one physical DXGI adapter.</summary>
internal readonly record struct GpuSharingBudget(long Luid, long Capacity, bool Unified)
{
    internal static GpuSharingBudget From(GpuInfosDto gpu, long sharedRamBytes)
    {
        if (gpu.AdapterLuid is not long luid || luid == 0 || sharedRamBytes <= 0) return default;
        var local = Bytes(gpu.BudgetGb);
        return new(luid, gpu.SeparateVideoBudget ? local : Math.Min(local, sharedRamBytes),
            !gpu.SeparateVideoBudget);
    }

    internal long Available(GpuInfosDto sample)
    {
        // A refresh can lower an offer. Changing the adapter or expanding a single pool
        // into separate pools requires a new registration with the matching topology.
        if (Capacity == 0 || sample.AdapterLuid != Luid || !Unified && !sample.SeparateVideoBudget) return 0;
        return Math.Min(Capacity, Math.Min(Bytes(sample.BudgetGb), Bytes(sample.AvailableGb)));
    }

    private static long Bytes(double? gib)
    {
        double bytes = gib.GetValueOrDefault() * (1L << 30);
        return bytes is > 0 and < long.MaxValue ? (long)bytes : 0;
    }
}
