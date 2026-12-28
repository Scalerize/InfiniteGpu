using System;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Peer;
using InfiniteGPU.Runtime.Delegation;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace InfiniteGPU.Desktop.Services;

/// <summary>One opt-in data channel for the exact result shape of the pending region.
/// A separate short-lived hub connection never blocks provider heartbeats.</summary>
internal sealed class RegionDelivery : IRegionDelivery
{
    private readonly HubConnection _hub;
    private readonly DirectOffer _offer;
    private readonly CancellationTokenSource _stop;
    private readonly byte[]?[] _outputs;
    private readonly DirectWindow _window;
    private Task _reader = Task.CompletedTask;

    private RegionDelivery(Uri origin, Func<string> credential, Func<bool> enabled, int outputs, CancellationToken ct)
    {
        _outputs = new byte[outputs][];
        _hub = new HubConnectionBuilder().WithUrl(new Uri(origin, "/taskhub"), options =>
        {
            options.Transports = HttpTransportType.WebSockets;
            options.SkipNegotiation = true;
            options.AccessTokenProvider = () => Task.FromResult<string?>(credential());
        }).Build();
        _offer = new DirectOffer();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lifetime = TimeSpan.FromSeconds(45);
        _stop.CancelAfter(lifetime);
        _window = new DirectWindow(enabled, _stop.Token, lifetime);
    }

    public static async ValueTask<IRegionDelivery?> BeginAsync(Uri origin, Func<string> credential,
        Func<bool> enabled, Guid quote, Guid task, int[] lengths, CancellationToken ct,
        Func<int, ReadOnlyMemory<byte>, int>? measuredLength = null)
    {
        if (!enabled() || lengths.Length is < 1 or > PortableRegionGraph.MaximumPorts) return null;
        lengths = (int[])lengths.Clone();
        if (!RegionOutputReader.Accepts(lengths)) return null;
        RegionDelivery? candidate = null;
        try
        {
            candidate = new RegionDelivery(origin, credential, enabled, lengths.Length, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var description = await candidate._offer.CreateAsync(timeout.Token).ConfigureAwait(false);
            if (!DirectPacket.ValidRegionDescription(description) || !candidate._window.IsOpen()) return null;
            await candidate._hub.StartAsync(timeout.Token).ConfigureAwait(false);
            if (!candidate._window.IsOpen() || !await candidate._hub.InvokeAsync<bool>(DirectPacket.Open, quote, task, description,
                timeout.Token).ConfigureAwait(false)) return null;
            var delivery = candidate;
            delivery._reader = delivery.ReceiveAsync(task, lengths, measuredLength);
            candidate = null;
            return delivery;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (candidate != null) await candidate.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ReceiveAsync(Guid task, int[] lengths,
        Func<int, ReadOnlyMemory<byte>, int>? measuredLength)
    {
        try
        {
            var ct = _stop.Token;
            var answer = await _hub.InvokeAsync<string?>(DirectPacket.Wait, task, ct).ConfigureAwait(false);
            if (answer == null || !_window.IsOpen()) return;
            await using var peer = await _offer.OpenAsync(answer, ct).ConfigureAwait(false);
            await RegionOutputReader.ReadAsync(peer, lengths, (i, data) => Volatile.Write(ref _outputs[i], data),
                _window.IsOpen, ct, measuredLength).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Partial files are never visible. The caller verifies each complete copy against the API receipt.
        }
    }

    public byte[]? Take(int index)
    {
        var bytes = Interlocked.Exchange(ref _outputs[index], null);
        return _window.IsOpen() ? bytes : null;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _reader.ConfigureAwait(false);
            await _hub.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        finally
        {
            Array.Clear(_outputs);
            _offer.Dispose();
            _stop.Dispose();
        }
    }
}
