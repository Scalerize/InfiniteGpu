using System.Buffers;
using System.Buffers.Binary;
using System.Threading.Channels;
using DataChannelDotnet;
using DataChannelDotnet.Events;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Peer;

/// <summary>Reliable ordered SCTP. Fragment large activations and bound both the byte count and outstanding frames.</summary>
internal sealed class DirectChannel : IMessageChannel
{
    internal const int PacketLimit = 16384;
    internal const int MessageCredit = 2;
    internal int FrameLimit => _maximum;
    private const int Header = 13;
    private const uint Magic = 0x01475049;
    private const byte EndAck = 0xFE;
    private readonly IRtcDataChannel _data;
    private readonly Action _release;
    private readonly int _maximum;
    private readonly TimeSpan _timeout;
    private readonly Channel<Message> _incoming = Channel.CreateBounded<Message>(
        new BoundedChannelOptions(MessageCredit) { SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false });
    private readonly TaskCompletionSource _ack = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private byte[]? _body;
    private MessageKind _kind;
    private int _offset;
    private int _disposed;
    private bool _failed;
    private bool _receivedEnd;
    private long _received;
    public long SentBytes { get; private set; }
    public long ReceivedBytes => Interlocked.Read(ref _received);

    public DirectChannel(IRtcDataChannel data, Action release, int maximum, TimeSpan timeout)
    {
        _data = data;
        _release = release;
        _maximum = maximum;
        _timeout = timeout;
        data.OnBinaryReceivedSafe += Receive;
        data.OnClose += _ => Closed();
        data.OnError += (_, _) => Closed();
    }

    private void Closed()
    {
        _incoming.Writer.TryComplete(new EndOfStreamException("Direct channel closed."));
        _closed.TrySetResult();
    }

    private void Receive(IRtcDataChannel _, RtcBinaryReceivedEventSafe message)
    {
        // The native callback owns its memory only during this call.
        lock (_gate)
        {
            if (_disposed != 0 || _failed) return;
            try
            {
                var packet = message.Data;
                if (packet.Length == 1 && packet[0] == EndAck) { _ack.TrySetResult(); return; }
                if (packet.Length is < Header or > PacketLimit || BinaryPrimitives.ReadUInt32LittleEndian(packet) != Magic)
                    throw new InvalidDataException("Invalid direct packet.");
                var kind = (MessageKind)packet[4];
                int length = BinaryPrimitives.ReadInt32LittleEndian(packet[5..]);
                int position = BinaryPrimitives.ReadInt32LittleEndian(packet[9..]);
                var fragment = packet[Header..];
                if (kind is not (MessageKind.Execute or MessageKind.Result or MessageKind.Finish) ||
                    length < 0 || length > _maximum || position != _offset || fragment.Length > length - position ||
                    fragment.IsEmpty != (length == 0) || (kind == MessageKind.Finish) != (length == 0))
                    throw new InvalidDataException("Invalid direct fragment.");
                if (_body == null)
                {
                    _body = GC.AllocateUninitializedArray<byte>(length);
                    _kind = kind;
                }
                if (_body.Length != length || kind != _kind) throw new InvalidDataException("Mismatched fragments.");
                fragment.CopyTo(_body.AsSpan(position));
                _offset += fragment.Length;
                Interlocked.Add(ref _received, packet.Length);
                if (_offset != length) return;
                if (!_incoming.Writer.TryWrite(new Message(kind, _body))) throw new IOException("Direct peer exceeded message credit.");
                _offset = 0;
                _body = null;
            }
            catch (Exception ex)
            {
                _failed = true;
                _incoming.Writer.TryComplete(ex);
            }
        }
    }

    public ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (bytes.Length > _maximum || kind is not (MessageKind.Execute or MessageKind.Result or MessageKind.Finish))
            throw new InvalidDataException("Direct message exceeds the frame limit.");
        var packet = ArrayPool<byte>.Shared.Rent(Math.Min(Header + bytes.Length, PacketLimit));
        try
        {
            var span = packet.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(span, Magic);
            span[4] = (byte)kind;
            BinaryPrimitives.WriteInt32LittleEndian(span[5..], bytes.Length);
            int position = 0;
            do
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(bytes.Length - position, PacketLimit - Header);
                BinaryPrimitives.WriteInt32LittleEndian(span[9..], position);
                bytes.Span.Slice(position, count).CopyTo(span[Header..]);
                _data.Send(span[..(Header + count)]);
                SentBytes += Header + count;
                position += count;
            } while (position < bytes.Length);
        }
        finally { ArrayPool<byte>.Shared.Return(packet, clearArray: true); }
        return kind == MessageKind.Finish ? new ValueTask(_ack.Task.WaitAsync(_timeout, ct)) : ValueTask.CompletedTask;
    }

    public async ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        var frame = await _incoming.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
        if (frame.Body.Length > maxBytes) throw new InvalidDataException("Direct frame is too large.");
        if (frame.Kind == MessageKind.Finish)
        {
            _receivedEnd = true;
            _data.Send([(byte)EndAck]);
        }
        return frame;
    }

    internal void CloseNative()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _data.OnBinaryReceivedSafe -= Receive;
        _data.Dispose();
        Closed();
    }

    public async ValueTask DisposeAsync()
    {
        if (_receivedEnd && _disposed == 0)
        {
            try { await _closed.Task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        _release();
    }
}
