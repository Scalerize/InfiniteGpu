using System.Text.Json;

namespace InfiniteGPU.Desktop.Services;

internal sealed partial class AppContainerWorker
{
    internal async Task<T?> ReadReportAsync<T>(JsonSerializerOptions options, CancellationToken ct) where T : class
    {
        using var cancel = ct.Register(static state => ((AppContainerWorker)state!).Stop(), this);
        var report = ReadAsync();
        // Drain both streams while waiting. Model-controlled diagnostics must never be logged.
        var errors = Error.CopyToAsync(Stream.Null, ct);
        await Task.WhenAll(Process.WaitForExitAsync(ct), report, errors).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return await report.ConfigureAwait(false);

        async Task<T?> ReadAsync()
        {
            var buffer = new byte[(128 << 10) + 1];
            int length = await Output.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false);
            if (length == buffer.Length)
            {
                await Output.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
                return null;
            }
            return length == 0 ? null : JsonSerializer.Deserialize<T>(buffer.AsSpan(0, length), options);
        }
    }
}
