using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;

namespace InfiniteGPU.Compute.Transport;

public enum MessageKind : byte
{
    Offer = 1, Assignment, Missing, Block, Ready, Execute, Result, Finish, Error, Probe, Inventory,
    Begin, Progress, Completed, Accepted, SaveAdapter, Upload, Negotiate, Candidate, Direct, Relay, Pause,
    GetCheckpoint, Checkpoint, GetDataset, Dataset,
    // Only the two private AppContainer handles accept tokenizer operations.
    EncodeText, DecodeTokens,
    // The control channel supplies one short-lived signed projection set per batch entry.
    GetMedia, Media,
    // One staged code matrix per output. Grants are single-use and restricted to the leader.
    SaveCodes, Codes, CodesAccepted,
    // Private decoder pipes only. A fixed-size group number is echoed after the replacement is complete.
    LoadWeightPhase
}

public readonly record struct Message(MessageKind Kind, byte[] Body)
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { MaxDepth = 24 };
    public T Read<T>(MessageKind expected)
    {
        Ensure(expected);
        return JsonSerializer.Deserialize<T>(Body, Options) ?? throw new InvalidDataException("Null transport message.");
    }

    public void Ensure(MessageKind expected)
    {
        if (Kind == MessageKind.Error) throw new InvalidOperationException("The assigned peer reported an execution error.");
        if (Kind != expected) throw new InvalidDataException("Unexpected transport message.");
    }
}

public interface IMessageChannel : IAsyncDisposable
{
    ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> bytes, CancellationToken ct);
    ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct);
    long SentBytes { get; }
    long ReceivedBytes { get; }
}

public static class ChannelExtensions
{
    public static ValueTask SendJsonAsync<T>(this IMessageChannel channel, MessageKind kind, T value, CancellationToken ct)
        => channel.SendAsync(kind, JsonSerializer.SerializeToUtf8Bytes(value, Message.Options), ct);
}

/// <summary>One writer and one reader. A short typed prefix bounds allocation before receiving a binary payload.</summary>
public sealed class SocketChannel(WebSocket socket, TimeSpan operationTimeout, int frameLimit) : IMessageChannel
{
    private const int PrefixLength = 12;
    private const uint Magic = 0x01475049; // I P G + protocol version 1, little endian
    private readonly byte[] _write = new byte[PrefixLength];
    private readonly byte[] _read = new byte[PrefixLength];
    private bool _disposed;
    public long SentBytes { get; private set; }
    public long ReceivedBytes { get; private set; }

    public async ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (bytes.Length > frameLimit) throw new InvalidDataException("Frame exceeds the negotiated limit.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(operationTimeout);
        BinaryPrimitives.WriteUInt32LittleEndian(_write, Magic);
        _write[4] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(_write.AsSpan(8), bytes.Length);
        await socket.SendAsync(_write.AsMemory(), WebSocketMessageType.Binary, bytes.IsEmpty, lifetime.Token).ConfigureAwait(false);
        if (!bytes.IsEmpty)
            await socket.SendAsync(bytes, WebSocketMessageType.Binary, true, lifetime.Token).ConfigureAwait(false);
        SentBytes += PrefixLength + bytes.Length;
    }

    public async ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(operationTimeout);
        bool finished = await ReadPartAsync(_read, lifetime.Token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(_read.AsSpan(8));
        if (BinaryPrimitives.ReadUInt32LittleEndian(_read) != Magic ||
            length < 0 || length > maxBytes || length > frameLimit || finished != (length == 0) ||
            !Enum.IsDefined((MessageKind)_read[4]))
            throw new InvalidDataException("Invalid frame prefix.");
        var payload = GC.AllocateUninitializedArray<byte>(length);
        if (length > 0 && !await ReadPartAsync(payload, lifetime.Token).ConfigureAwait(false))
            throw new InvalidDataException("Frame is longer than declared.");
        ReceivedBytes += PrefixLength + length;
        return new((MessageKind)_read[4], payload);
    }

    private async ValueTask<bool> ReadPartAsync(Memory<byte> buffer, CancellationToken ct)
    {
        while (true)
        {
            var next = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (next.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException("Worker connection closed.");
            if (next.MessageType != WebSocketMessageType.Binary || next.Count == 0)
                throw new InvalidDataException("Expected a non-empty binary fragment.");
            buffer = buffer[next.Count..];
            if (buffer.IsEmpty) return next.EndOfMessage;
            if (next.EndOfMessage) throw new InvalidDataException("Truncated message.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var lifetime = new CancellationTokenSource(operationTimeout);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        finally { socket.Dispose(); }
    }
}
