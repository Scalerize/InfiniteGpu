using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using DataChannelDotnet.Bindings;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Peer;

/// <summary>One outbound, ordered data channel for the current region's results.</summary>
public sealed class RegionAnswer : IDisposable
{
    private static readonly Lazy<bool> Loader = new(Load);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly DirectNegotiation.Connection _connection;
    private IMessageChannel? _peer;
    private int _acknowledge;

    public static bool Available => Loader.Value;

    public RegionAnswer() => _connection = new([], DirectPacket.Block, Timeout);

    /// <summary>Restrict this single transfer to public IPv6 on the selected interface.</summary>
    public RegionAnswer(IPAddress publicIpv6) =>
        _connection = new([], DirectPacket.Block, Timeout, new PublicRegionRoute(publicIpv6));

    public static bool IsPublicIPv6(IPAddress address) => PublicRegionRoute.IsPublic(address);

    private static bool Load()
    {
        try
        {
            string name = OperatingSystem.IsAndroid() ? "libdatachannel.so" : "datachannel";
            if (!NativeLibrary.TryLoad(name, typeof(Rtc).Assembly, null, out var library)) return false;
            try
            {
                foreach (string entry in new[] { "rtcCreatePeerConnection", "rtcSetRemoteDescription",
                    "rtcSetDataChannelCallback", "rtcSetMessageCallback", "rtcSendMessage", "rtcDeletePeerConnection" })
                    if (!NativeLibrary.TryGetExport(library, entry, out _)) return false;
                return true;
            }
            finally { NativeLibrary.Free(library); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    public async Task<string> AnswerAsync(string offer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!DirectPacket.ValidRegionDescription(offer)) throw new InvalidDataException("Invalid WebRTC offer.");
        var answer = await _connection.AnswerAsync(offer, Timeout, ct).ConfigureAwait(false);
        if (!DirectPacket.ValidRegionDescription(answer)) throw new InvalidDataException("Invalid WebRTC answer.");
        return answer;
    }

    public async Task OpenAsync(CancellationToken ct) =>
        _peer = await _connection.OpenAsync(Timeout, ct).ConfigureAwait(false);

    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct, Func<bool>? allowed = null)
    {
        if (_peer == null || data.IsEmpty || data.Length > DirectPacket.MaximumRegionBytes - _acknowledge)
            throw new InvalidDataException("Invalid direct result size.");
        while (!data.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            if (allowed?.Invoke() == false) throw new OperationCanceledException("Direct transfers are disabled.");
            int count = Math.Min(data.Length, DirectPacket.Block);
            await _peer.SendAsync(MessageKind.Result, data[..count], ct).ConfigureAwait(false);
            var credit = await _peer.ReceiveAsync(sizeof(int), ct).ConfigureAwait(false);
            credit.Ensure(MessageKind.Execute);
            _acknowledge += count;
            if (credit.Body.Length != sizeof(int) || BinaryPrimitives.ReadInt32LittleEndian(credit.Body) != _acknowledge)
                throw new InvalidDataException("Invalid transfer acknowledgement.");
            data = data[count..];
        }
    }

    public ValueTask FinishAsync(CancellationToken ct) =>
        _peer?.SendAsync(MessageKind.Finish, ReadOnlyMemory<byte>.Empty, ct) ?? ValueTask.CompletedTask;

    public void Dispose() => _connection.Dispose();
}
