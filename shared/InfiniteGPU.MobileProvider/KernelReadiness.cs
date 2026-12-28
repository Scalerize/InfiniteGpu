namespace InfiniteGPU.MobileProvider;

/// <summary>Only the wait for the OS to attach a new service can raise this signal.</summary>
internal sealed class KernelBindingTimeoutException : TimeoutException;

/// <summary>Checks one private engine per app lifetime. A canceled caller never poisons the next check.</summary>
internal sealed class KernelReadiness(IKernelHost host)
{
    private enum Proof { Pending, Rejected, Verified }

    internal static readonly TimeSpan BindingTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ComputeTimeout = TimeSpan.FromSeconds(12);
    private readonly SemaphoreSlim _checking = new(1, 1);
    private volatile Proof _result;

    internal bool Verified => _result == Proof.Verified;

    internal async Task<bool> IsReadyAsync(CancellationToken ct)
    {
        await _checking.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_result != Proof.Pending) return Verified;
            bool ready = await ProbeAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _result = ready ? Proof.Verified : Proof.Rejected;
            return ready;
        }
        finally { _checking.Release(); }
    }

    private async Task<bool> ProbeAsync(CancellationToken ct)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(2 * BindingTimeout + ComputeTimeout);
            IKernelChannel binding;
            try { binding = await host.OpenAsync(budget.Token).ConfigureAwait(false); }
            catch (KernelBindingTimeoutException) when (!budget.IsCancellationRequested)
            {
                // A cold OS can defer OnServiceConnected. Retry binding once, before sending any graph.
                // This gate is never used for registrations or to replay a running lease.
                budget.Token.ThrowIfCancellationRequested();
                binding = await host.OpenAsync(budget.Token).ConfigureAwait(false);
            }
            await using var channel = binding;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, channel.Disconnected);
            timeout.CancelAfter(ComputeTimeout);
            timeout.Token.ThrowIfCancellationRequested();
            return await PortableExecution.ProbeAsync(channel, timeout.Token).ConfigureAwait(false)
                && !timeout.IsCancellationRequested;
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }
}
