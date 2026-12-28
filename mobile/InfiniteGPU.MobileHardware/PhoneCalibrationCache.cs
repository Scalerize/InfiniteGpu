using InfiniteGPU.Runtime;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>One in-flight probe per process. A stalled native call retains its resources until it returns.</summary>
internal sealed class PhoneCalibrationCache(Func<bool> budget, Func<Func<bool>, IEnumerable<IRegionBackend>> targets,
    TimeSpan duration)
{
    private readonly Lock _gate = new();
    private sealed record Request(string? Renderer, CancellationToken Owner, bool IncludeMatrixChain);
    private Request? _request;
    private Task? _work;
    private PhoneCalibration? _latest;
    private bool _interrupted;

    // The dashboard may read an intermediate snapshot. Keep the provider CPU-only while a driver is busy.
    internal PhoneCalibration? Latest => Volatile.Read(ref _latest);
    internal PhoneCalibration? Completed
    {
        get { lock (_gate) return _work == null && !_interrupted ? Latest : null; }
    }

    internal async Task<PhoneCalibration> ReadAsync(string? renderer, TimeSpan wait, CancellationToken ct,
        bool includeMatrixChain = false)
    {
        ct.ThrowIfCancellationRequested();
        Task? work;
        lock (_gate)
        {
            // Vulkan identification may finish after the first dashboard request timed out.
            // Withdraw the old evidence immediately, including when a new probe has to wait.
            if (_request != null && _request.Renderer != renderer)
            {
                Volatile.Write(ref _request, null);
                Volatile.Write(ref _latest, null);
            }
            if (_request == null || _work == null && _interrupted)
            {
                if (!budget()) return Latest ?? PhoneCalibration.Empty;
                _interrupted = false;
                Volatile.Write(ref _request, new(renderer, ct, includeMatrixChain));
                _work ??= Task.Run(MeasurePendingAsync);
            }
            work = _work;
        }
        if (work == null) return Latest ?? PhoneCalibration.Empty;
        try { await work.WaitAsync(wait, ct).ConfigureAwait(false); }
        catch (TimeoutException) { /* A reader with a shorter deadline may use a partial snapshot. */ }
        ct.ThrowIfCancellationRequested();
        return Latest ?? PhoneCalibration.Empty;
    }

    // Coalesce changes while a driver drains. No replacement can run concurrently with it.
    private async Task MeasurePendingAsync()
    {
        while (true)
        {
            var request = Volatile.Read(ref _request);
            if (request != null) await SampleAsync(request).ConfigureAwait(false);
            lock (_gate)
            {
                if (!ReferenceEquals(request, _request)) continue;
                _work = null;
                return;
            }
        }
    }

    private async Task SampleAsync(Request request)
    {
        using var deadline = new CancellationTokenSource(duration);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(request.Owner, deadline.Token);
        bool Allowed() => !stop.IsCancellationRequested && ReferenceEquals(request, Volatile.Read(ref _request));
        void Publish(PhoneCalibration sample)
        {
            stop.Token.ThrowIfCancellationRequested();
            lock (_gate)
                if (ReferenceEquals(request, _request)) Volatile.Write(ref _latest, sample);
        }

        var observer = ObserveBudgetAsync(stop, request);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            Publish(PhoneCalibration.Measure(request.Renderer, targets(Allowed), Allowed, stop.Token, Publish,
                request.IncludeMatrixChain));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never repeat a failed or overdue driver. A user cancellation or budget veto is transient.
            if (stop.IsCancellationRequested && !deadline.IsCancellationRequested)
                lock (_gate)
                    if (ReferenceEquals(request, _request)) _interrupted = true;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await observer.ConfigureAwait(false);
        }
    }

    // Budget sampling stays outside the timed matrix runs.
    private async Task ObserveBudgetAsync(CancellationTokenSource stop, Request request)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
            while (ReferenceEquals(request, Volatile.Read(ref _request)) && budget())
                await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (Exception) { /* Stop the measurement when thermal or memory information is unavailable. */ }
        await stop.CancelAsync().ConfigureAwait(false);
    }
}
