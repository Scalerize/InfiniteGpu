using System.Threading.Channels;

namespace InfiniteGPU.Backend.Features.Dispatch.Application;

/// <summary>Entries are hints only. Pending jobs and their reservations are durable in SQL.</summary>
public sealed class DispatchWakeup
{
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite,
        AllowSynchronousContinuations = false
    });

    public void Signal() => _signals.Writer.TryWrite(true);

    internal async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken stoppingToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        limit.CancelAfter(timeout);
        try { return await _signals.Reader.ReadAsync(limit.Token); }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { return false; }
    }
}
