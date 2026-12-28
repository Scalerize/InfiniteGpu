namespace InfiniteGPU.Mobile.Diagnostics.Vulkan;

internal sealed record VulkanResult(string Device, float[] Output, double ElapsedMs, string Renderer);

/// <summary>One reference case for the manual diagnostic, the production probe and its host tests.</summary>
internal static class ConvolutionSample
{
    internal static float[] Input => [1, 2, 3, 4, 5, 6, 7, 8, 9];
    internal static float[] Filter => [-1, -1, 1, 0];
    internal static float[] Expected => [1, 0, -2, -3];
}

/// <summary>Only the diagnostic allocation is budgeted here. Shared RAM is never reported as dedicated VRAM.</summary>
internal readonly record struct GpuProbeBudget(long Total, long Available, long LowMemoryThreshold,
    bool LowMemory, int BatteryPercent, bool PowerSaving, bool Cool, bool Foreground, bool Unlocked)
{
    internal const long AllocationLimit = 4L << 20;
    // Leave room for compiler and driver overhead above Android's own pressure threshold.
    private const long Headroom = 128L << 20;

    internal bool PermitsProbe => !LowMemory && LowMemoryThreshold > 0 && Available <= Total &&
        Available > LowMemoryThreshold && Available - LowMemoryThreshold >= Headroom + AllocationLimit &&
        BatteryPercent is >= 20 and <= 100 && !PowerSaving && Cool && Foreground && Unlocked;
}

/// <summary>Process-local hardware identity only. No worker eligibility, user data or network traffic.</summary>
internal sealed class GpuDiscovery(Func<GpuProbeBudget> budget, Func<long, Func<bool>, Task<VulkanResult>> run)
{
    private readonly Lock _gate = new();
    private Task<string?>? _probe;

    internal async Task<string?> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task<string?> pending;
        lock (_gate)
        {
            // A sleeping or resource-constrained phone can try on its next metrics refresh.
            // Once launched, share the same probe across all callers, even after a driver failure.
            if (_probe == null && !CanRun()) return null;
            pending = _probe ??= IdentifyAsync();
        }

        // A slow driver must not hide CPU, memory or storage readings. A future refresh
        // can pick up a successful result without starting a second GPU operation.
        try { return await pending.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
    }

    private bool CanRun()
    {
        try { return budget().PermitsProbe; }
        catch (Exception) { return false; }
    }

    private async Task<string?> IdentifyAsync()
    {
        try
        {
            var result = await run(GpuProbeBudget.AllocationLimit, CanRun).ConfigureAwait(false);
            if (!result.Output.AsSpan().SequenceEqual(ConvolutionSample.Expected) ||
                string.IsNullOrWhiteSpace(result.Renderer) || result.Renderer.Length > 255 ||
                result.Renderer.Any(char.IsControl)) return null;
            return result.Renderer;
        }
        // Vulkan is optional. Cache negative results too, instead of retrying a broken driver every minute.
        catch (Exception) { return null; }
    }
}
