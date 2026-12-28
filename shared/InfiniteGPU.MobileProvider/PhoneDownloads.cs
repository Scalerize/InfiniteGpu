using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.MobileProvider;

/// <summary>One download per signed-in account. Destination ownership remains with Android.</summary>
public sealed class PhoneDownloads(Uri api, string credential, CancellationToken lifetime,
    TransferMetrics? transfers = null) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _active;
    private Guid _id;
    private Task? _transfer;
    private bool _disposed;

    public static string Filename(ArtifactAddress address)
    {
        var name = new string(address.InputName.Take(72).Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_')
            .ToArray());
        return "InfiniteGPU-" + name + "." + ArtifactReference.DownloadExtension(address.FileExtension);
    }

    public bool TryStart(FileRequest request, IPhoneDestination destination, Action<PhoneDownloadProgress> report)
    {
        var address = request.Address();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lifetime.ThrowIfCancellationRequested();
            if (_active != null) return false;
            _id = request.Id;
            var source = _active = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            source.CancelAfter(TimeSpan.FromMinutes(60));
            _transfer = Task.Run(() => DownloadAsync(request.Id, address, destination, source, report));
            return true;
        }
    }

    public bool Cancel(Guid? id = null)
    {
        lock (_gate)
        {
            if (_active == null || id != null && id != _id) return false;
            _ = _active.CancelAsync();
            return true;
        }
    }

    private async Task DownloadAsync(Guid id, ArtifactAddress address, IPhoneDestination destination,
        CancellationTokenSource source, Action<PhoneDownloadProgress> report)
    {
        var ct = source.Token;
        string phase = "failed";
        try
        {
            bool saved = await destination.SaveAsync(Filename(address), async (stream, budget) =>
            {
                using var http = MobileArtifacts.CreateClient(api);
                var files = new MobileArtifacts(http, credential, PhoneProvider.StorageHost(api), transfers: transfers);
                await files.CopyAsync(address, stream, Math.Min(4L << 30, budget),
                    (received, total) => report(new(id, "downloading", received, total)), ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            phase = saved ? "saved" : "canceled";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { phase = "canceled"; }
        catch (Exception) { /* Report only the category. Never disclose storage URLs or local paths. */ }
        finally
        {
            lock (_gate) _active = null;
            source.Dispose();
        }
        if (!lifetime.IsCancellationRequested) report(new(id, phase));
    }

    public async ValueTask DisposeAsync()
    {
        Task? pending;
        lock (_gate)
        {
            _disposed = true;
            pending = _transfer;
        }
        Cancel();
        if (pending != null) await pending.ConfigureAwait(false);
    }
}

public sealed record PhoneDownloadProgress(Guid Id, string Phase, long? Received = null, long? Total = null);

public interface IPhoneDestination
{
    Task<bool> SaveAsync(string filename, Func<Stream, long, Task> write, CancellationToken ct);
}
