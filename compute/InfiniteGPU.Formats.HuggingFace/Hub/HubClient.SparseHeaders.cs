using System.Net.Http.Headers;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // Reserve at least half the per-host connections for foreground reads.
    // Never block a current row waiting for a speculative slot to become free.
    private const int PendingLimit = 4;
    private int _pending;

    /// <summary>Overlap redirects and response headers for widely separated
    /// rows. Only the foreground reader consumes bodies, in digest order. Each
    /// pending response is subject to the same host and byte-range checks.</summary>
    private sealed class SparseHeaders(HubClient client, Uri address, long first, long stride,
        long width, long rows, CancellationToken ct) : IAsyncDisposable
    {
        private readonly Queue<Task<HttpResponseMessage>> _queue = new(PendingLimit);
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        private long _current = -1;

        internal Task<HttpResponseMessage> Open(long start, long end)
        {
            long row = (start - first) / stride;
            long offset = checked(first + row * stride);
            if (start < offset || start > end || end != checked(offset + width - 1) || row >= rows)
                throw TensorSource.Invalid();
            // A disconnected body resumes at its unread suffix. Later rows
            // already in flight must remain in their original queue positions.
            if (row == _current) return client.OpenAsync(address, new RangeHeaderValue(start, end), ct);
            if (row != _current + 1 || start != offset) throw TensorSource.Invalid();
            _current = row;
            if (_queue.TryDequeue(out var response))
                Interlocked.Decrement(ref client._pending);
            else response = client.OpenAsync(address, new RangeHeaderValue(start, end), ct);

            while (_current + _queue.Count + 1 < rows && !ct.IsCancellationRequested)
            {
                if (Interlocked.Increment(ref client._pending) > PendingLimit)
                {
                    Interlocked.Decrement(ref client._pending);
                    break;
                }
                long next = checked(offset + (_queue.Count + 1) * stride);
                _queue.Enqueue(client.OpenAsync(address, new RangeHeaderValue(next, next + width - 1), _stop.Token));
            }
            return response;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_queue.Count == 0) return;
                await _stop.CancelAsync();
                await Task.WhenAll(_queue);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or
                InvalidDataException or ObjectDisposedException)
            {
                // The foreground read has already failed or been cancelled.
            }
            finally
            {
                Interlocked.Add(ref client._pending, -_queue.Count);
                _stop.Dispose();
                foreach (var pending in _queue)
                    if (pending.IsCompletedSuccessfully) (await pending).Dispose();
            }
        }
    }
}
