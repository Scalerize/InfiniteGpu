using InfiniteGPU.Mobile.Diagnostics.Vulkan;

internal static class GpuDiscoveryTests
{
    internal static async Task RunAsync()
    {
        static void Check(bool success)
        {
            if (!success) throw new InvalidOperationException("GPU discovery invariant failed.");
        }

        var ready = new GpuProbeBudget(4L << 30, 512L << 20, 128L << 20, false, 20, false, true, true, true);
        var current = ready;
        var source = new TaskCompletionSource<VulkanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        long allocated = 0;
        Func<bool>? beforeSubmit = null;
        var discovery = new GpuDiscovery(() => current, (limit, permitted) =>
        {
            calls++;
            allocated = limit;
            beforeSubmit = permitted;
            return source.Task;
        });
        foreach (var denied in new[]
        {
            default,
            ready with { LowMemory = true },
            ready with { LowMemoryThreshold = -1 },
            ready with { Available = ready.Total + 1 },
            ready with { Available = ready.LowMemoryThreshold + (128L << 20) },
            ready with { Available = long.MinValue },
            ready with { BatteryPercent = 19 },
            ready with { BatteryPercent = 101 },
            ready with { BatteryPercent = int.MinValue },
            ready with { PowerSaving = true },
            ready with { Cool = false },
            ready with { Foreground = false },
            ready with { Unlocked = false }
        })
        {
            current = denied;
            Check(await discovery.ReadAsync(default) == null && calls == 0);
        }

        current = ready;
        var first = discovery.ReadAsync(default);
        using var lifetime = new CancellationTokenSource();
        var second = discovery.ReadAsync(lifetime.Token);
        lifetime.Cancel();
        try { await second; throw new InvalidOperationException("Expected caller cancellation."); }
        catch (OperationCanceledException) { }
        Check(calls == 1 && allocated == 4L << 20 && beforeSubmit!());
        current = ready with { Foreground = false };
        Check(!beforeSubmit!());
        current = ready;
        var result = new VulkanResult("GPU · Vulkan 1.0 · driver 123", [1, 0, -2, -3], 12, "GPU");
        source.SetResult(result);
        Check(await first == "GPU");
        Check(await discovery.ReadAsync(default) == "GPU" && calls == 1);

        foreach (var invalid in new[]
        {
            result with { Renderer = "GPU\nspoof" },
            result with { Renderer = " " },
            result with { Output = [1, 0, -2] },
            result with { Output = [1, 0, -2, float.NaN] },
            result with { Output = [1, 0, -2, -4] }
        })
        {
            var mismatch = new GpuDiscovery(() => ready, (_, _) => Task.FromResult(invalid));
            Check(await mismatch.ReadAsync(default) == null);
        }

        var unavailable = new GpuDiscovery(() => throw new InvalidOperationException(), (_, _) => Task.FromResult(result));
        Check(await unavailable.ReadAsync(default) == null);
        calls = 0;
        var failed = new GpuDiscovery(() => ready, (_, _) =>
        {
            calls++;
            throw new DllNotFoundException();
        });
        Check(await failed.ReadAsync(default) == null && await failed.ReadAsync(default) == null && calls == 1);

        calls = 0;
        var slow = new TaskCompletionSource<VulkanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new GpuDiscovery(() => ready, (_, _) => { calls++; return slow.Task; });
        Check(await delayed.ReadAsync(default) == null);
        slow.SetResult(result);
        Check(await delayed.ReadAsync(default) == "GPU" && calls == 1);
        Console.WriteLine("PASS local GPU identity, exact FP32 evidence, Android budgets, cancellation, timeout and single-flight discovery.");
    }
}
