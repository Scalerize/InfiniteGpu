using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;

internal static class KernelReadinessTests
{
    internal static async Task RunAsync()
    {
        await CancelInFlightAsync();
        var recovered = new Host(attempt => attempt == 1
            ? throw new KernelBindingTimeoutException() : new TestKernelHost.TestChannel());
        var check = new KernelReadiness(recovered);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => check.IsReadyAsync(default)));
        if (results.Any(result => !result) || !check.Verified || recovered.Binds != 2) throw new InvalidDataException();

        await RejectAsync(_ => throw new KernelBindingTimeoutException(), attempts: 2);
        await RejectAsync(_ => throw new UnauthorizedAccessException());
        await RejectAsync(_ => throw new InvalidDataException());
        await RejectAsync(_ => throw new TimeoutException());
        await RejectAsync(_ => new BadResponse());
        await RejectAsync(_ => new BadResponse(new InvalidDataException()));
        await RejectAsync(_ => new BadResponse(new KernelBindingTimeoutException()));
        var partial = new ManagedFailure();
        await RejectAsync(_ => partial);
        if (partial.Native != 1 || partial.Managed != 1)
            throw new InvalidDataException("A failed managed probe must block the full phone profile without retry.");

        using var cancel = new CancellationTokenSource();
        var canceled = new Host(attempt =>
        {
            if (attempt != 1) return new TestKernelHost.TestChannel();
            cancel.Cancel();
            throw new KernelBindingTimeoutException();
        });
        var fresh = new KernelReadiness(canceled);
        try { await fresh.IsReadyAsync(cancel.Token); throw new InvalidDataException(); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        if (canceled.Binds != 1 || !await fresh.IsReadyAsync(default) || canceled.Binds != 2)
            throw new InvalidDataException("A canceled probe retried or prevented a later check.");
        Console.WriteLine("PASS bounded cold bind retry only, no permission, invalid-response or execution retry, cancellation during a probe.");
    }

    private static async Task CancelInFlightAsync()
    {
        using var owner = new CancellationTokenSource();
        using var waiter = new CancellationTokenSource();
        var channel = new PendingChannel();
        var host = new Host(attempt => attempt == 1 ? channel : new TestKernelHost.TestChannel());
        var check = new KernelReadiness(host);
        var probing = check.IsReadyAsync(owner.Token);
        await channel.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (check.Verified) throw new InvalidDataException("A pending probe cannot authorize a worker.");
        var queued = check.IsReadyAsync(waiter.Token);
        waiter.Cancel();
        await CanceledAsync(queued);
        if (probing.IsCompleted || channel.Disposed || host.Binds != 1) throw new InvalidDataException();
        owner.Cancel();
        await CanceledAsync(probing);
        if (check.Verified || !channel.Disposed || host.Binds != 1 || !await check.IsReadyAsync(default) || host.Binds != 2)
            throw new InvalidDataException("Cancellation must release the channel and permit a future check.");

        static async Task CanceledAsync(Task<bool> task)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) { return; }
            throw new InvalidDataException("Expected the check to propagate cancellation.");
        }
    }

    private static async Task RejectAsync(Func<int, IKernelChannel> open, int attempts = 1)
    {
        var host = new Host(open);
        var check = new KernelReadiness(host);
        if (await check.IsReadyAsync(default) || check.Verified || await check.IsReadyAsync(default) || host.Binds != attempts)
            throw new InvalidDataException("Incorrect retry after a refused binding or unverified response.");
    }

    private sealed class PendingChannel : IKernelChannel
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public CancellationToken Disconnected => CancellationToken.None;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        public async Task<RegionResult> ExecuteAsync(KernelCall call, PhoneAcceleration? acceleration, CancellationToken ct)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidDataException();
        }
    }

    private sealed class Host(Func<int, IKernelChannel> open) : IKernelHost
    {
        public int Binds;
        public Task<IKernelChannel> OpenAsync(CancellationToken ct) =>
            Task.FromResult(open(Interlocked.Increment(ref Binds)));
    }

    private sealed class ManagedFailure : IKernelChannel
    {
        internal int Native, Managed;
        public CancellationToken Disconnected => CancellationToken.None;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<RegionResult> ExecuteAsync(KernelCall call, PhoneAcceleration? acceleration, CancellationToken ct)
        {
            if (call.Region.RequiresManaged)
            {
                Managed++;
                throw new InvalidDataException("Synthetic failure in managed CPU execution.");
            }
            Native++;
            return new TestKernelHost.TestChannel().ExecuteAsync(call, acceleration, ct);
        }
    }

    private sealed class BadResponse(Exception? failure = null) : IKernelChannel
    {
        public CancellationToken Disconnected => CancellationToken.None;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<RegionResult> ExecuteAsync(KernelCall call, PhoneAcceleration? acceleration, CancellationToken ct) =>
            // Correct arithmetic alone is not proof of which engine actually ran the test.
            failure != null ? throw failure : Task.FromResult(new RegionResult([BitConverter.GetBytes(5f)],
                new ExecutionTarget(Processor.Cpu, "CPUExecutionProvider"), TimeSpan.Zero, []));
    }
}
