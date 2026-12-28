using System.Collections.Immutable;
using InfiniteGPU.Mobile.Bridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;

internal static class PhoneCalibrationCacheTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    internal static async Task RunAsync()
    {
        await CheckInterruptedAsync(cancelOwner: false);
        await CheckInterruptedAsync(cancelOwner: true);
        await CheckRendererChangeAsync();
        using var rejected = new CancellationTokenSource();
        rejected.Cancel();
        bool allowed = false;
        int attempts = 0;
        var cache = new PhoneCalibrationCache(() => allowed, _ => { ++attempts; return []; }, Limit);
        Check(await cache.ReadAsync(null, Limit, default) == PhoneCalibration.Empty && cache.Latest == null);
        allowed = true;
        await CancelledAsync(cache.ReadAsync(null, Limit, rejected.Token));
        Check(attempts == 0);
        var cpu = await cache.ReadAsync(null, Limit, default);
        Check(attempts == 1 && cpu.Summary.CpuGflops > 0 && cpu.Summary.CalibratedAt != null);
        Check(cpu.Proven.Length == 0 && cpu.Calibration is [{ Kind: "CPU", Verified: true, Selected: true }]);
        Check(ReferenceEquals(cpu, await cache.ReadAsync(null, Limit, default)));
        Console.WriteLine("PASS calibration snapshots, deadline, cancellation, timestamp and no overlapping driver probes.");
    }

    private static async Task CheckRendererChangeAsync()
    {
        using var blocked = new BlockedDriver();
        int attempts = 0;
        bool allowed = true;
        // Refuse the replacement during enumeration so this test never opens a Vulkan driver.
        var cache = new PhoneCalibrationCache(() => allowed, _ => (++attempts) switch
        {
            1 => [new TestDevice(), blocked],
            2 => throw new NotSupportedException(),
            _ => []
        }, Limit);
        var pending = cache.ReadAsync(null, Limit, default);
        try
        {
            await blocked.Entered.Task.WaitAsync(Limit);
            Check(cache.Latest?.Proven.Length == 1);
            var replacement = cache.ReadAsync("late", Limit, default);
            await blocked.Stopped.Task.WaitAsync(Limit);
            Check(cache.Latest == null && cache.Completed == null && attempts == 1);
            var latest = cache.ReadAsync("replacement", Limit, default);
            Check(attempts == 1);
            blocked.Resume.Set();
            await Task.WhenAll(pending, replacement, latest);
            Check(cache.Completed == null && attempts == 2);
            Check(await cache.ReadAsync("replacement", Limit, default) == PhoneCalibration.Empty && attempts == 2);
            var fresh = await cache.ReadAsync(null, Limit, default);
            Check(attempts == 3 && fresh.Proven.Length == 0 && fresh.Summary.CpuGflops > 0);
            Check(ReferenceEquals(fresh, cache.Completed));
            allowed = false;
            Check(await cache.ReadAsync("unavailable", Limit, default) == PhoneCalibration.Empty);
            Check(cache.Latest == null && cache.Completed == null && attempts == 3);
            Console.WriteLine("PASS delayed renderer, coalesced replacements, old profile withdrawn, " +
                "no driver during budget veto and no stale publication.");
        }
        finally { blocked.Resume.Set(); }
    }

    private static async Task CheckInterruptedAsync(bool cancelOwner)
    {
        using var owner = new CancellationTokenSource();
        using var blocked = new BlockedDriver();
        int attempts = 0;
        var prior = new TestDevice();
        var cache = new PhoneCalibrationCache(() => true, _ => ++attempts == 1 ? [prior, blocked] : [],
            cancelOwner ? Limit : TimeSpan.FromSeconds(3));
        var start = DateTimeOffset.UtcNow;
        var first = cache.ReadAsync(null, Limit, owner.Token);
        try
        {
            await blocked.Entered.Task.WaitAsync(Limit);
            var before = await cache.ReadAsync(null, TimeSpan.Zero, default);
            Check(before.Summary.CpuGflops > 0 && before.Summary.GpuGflops > 0 &&
                before.Summary.NpuGflops == null && before.Summary.NpuVerified == false);
            Check(before.Summary.CalibratedAt >= start && before.Summary.CalibratedAt <= DateTimeOffset.UtcNow &&
                before.Proven.SequenceEqual([prior.Target]) && cache.Completed == null);

            using var observer = new CancellationTokenSource();
            var pending = cache.ReadAsync(null, Limit, observer.Token);
            await observer.CancelAsync();
            await CancelledAsync(pending);
            Check(!blocked.Stopped.Task.IsCompleted && attempts == 1);
            if (cancelOwner)
            {
                await owner.CancelAsync();
                await CancelledAsync(first);
            }
            await blocked.Stopped.Task.WaitAsync(Limit);
            var other = cache.ReadAsync(null, Limit, default);
            Check(ReferenceEquals(before, await cache.ReadAsync(null, TimeSpan.Zero, default)));
            Check(cache.Completed == null && attempts == 1);
            blocked.Resume.Set();
            var after = await other;
            Check(ReferenceEquals(before, after) && after.Summary.CalibratedAt == before.Summary.CalibratedAt);
            if (!cancelOwner)
            {
                Check(ReferenceEquals(before, await first) && ReferenceEquals(before, cache.Completed));
                Check(ReferenceEquals(before, await cache.ReadAsync(null, Limit, default)) && attempts == 1);
            }
            else
            {
                Check(cache.Completed == null);
                var retry = await cache.ReadAsync(null, Limit, default);
                Check(attempts == 2 && retry.Summary.GpuGflops == null && retry.Proven.Length == 0);
            }
        }
        finally { blocked.Resume.Set(); }
    }

    private static async Task CancelledAsync(Task call)
    {
        try { await call; }
        catch (OperationCanceledException) { return; }
        throw new InvalidDataException("A cancelled calibration reader received a result.");
    }

    private static void Check(bool success, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(success))]
        string? check = null)
    {
        if (!success) throw new InvalidDataException("Calibration cache invariant failed: " + check);
    }

    // Test double for an earlier successful device. The native placement test runs separately.
    private sealed class TestDevice : IRegionBackend
    {
        public ExecutionTarget Target => new(Processor.Gpu, "test");
        public ICompiledRegion Compile(TensorRegion region, CancellationToken ct) =>
            new Session(Target, OrtRegionBackend.Cpu(1).Bind(region).Compile(region, ct));

        private sealed class Session(ExecutionTarget target, ICompiledRegion cpu) : ICompiledRegion
        {
            public ExecutionTarget? ObservedTarget => target;
            public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken ct) => cpu.Run(inputs, ct);
            public void Dispose() => cpu.Dispose();
        }
    }

    private sealed class BlockedDriver : IRegionBackend, IDisposable
    {
        public ExecutionTarget Target => new(Processor.Npu, "blocked");
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Resume { get; } = new();

        public ICompiledRegion Compile(TensorRegion region, CancellationToken ct)
        {
            using var notice = ct.Register(() => Stopped.TrySetResult());
            Entered.TrySetResult();
            if (!Resume.Wait(Limit)) throw new TimeoutException();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The late driver was not cancelled.");
        }

        public void Dispose() => Resume.Dispose();
    }
}
