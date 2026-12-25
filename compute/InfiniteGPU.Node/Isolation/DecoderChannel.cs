using System.Buffers.Binary;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Node;

internal sealed record IsolatedPhases(long Capacity, int Count, Func<int, CancellationToken, Task> LoadAsync);

/// <summary>Ordered, length-prefixed messages over the two private AppContainer handles.</summary>
internal sealed class DecoderChannel(Stream input, Stream output, IsolatedPhases? phases = null) : IMessageChannel
{
    private readonly byte[] _header = new byte[5];
    private bool _canRequestPhase;
    // Access is serialized by Order for the exact length of one verified local checkpoint.
    internal Stream Input => input;
    internal Stream Output => output;
    public long SentBytes { get; private set; }
    public long ReceivedBytes { get; private set; }

    public async ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (kind != MessageKind.LoadWeightPhase)
            _canRequestPhase = kind is MessageKind.Assignment or MessageKind.Execute;
        _header[0] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(_header.AsSpan(1), bytes.Length);
        await output.WriteAsync(_header, ct).ConfigureAwait(false);
        if (!bytes.IsEmpty) await output.WriteAsync(bytes, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
        SentBytes += _header.Length + bytes.Length;
    }

    public async ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct)
    {
        // A stage may need another group while the parent is waiting for Ready or Result.
        // Service it inside the same ordered exchange. Only a group number crosses the pipe.
        while (true)
        {
            await input.ReadExactlyAsync(_header, ct).ConfigureAwait(false);
            var kind = (MessageKind)_header[0];
            int length = BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(1));
            if (length < 0 || length > maxBytes || kind == MessageKind.LoadWeightPhase &&
                (length != sizeof(int) || phases == null || !_canRequestPhase))
                throw new InvalidDataException("Invalid isolated decoder message length or operation.");
            byte[] body = GC.AllocateUninitializedArray<byte>(length);
            await input.ReadExactlyAsync(body, ct).ConfigureAwait(false);
            ReceivedBytes += _header.Length + length;
            if (kind != MessageKind.LoadWeightPhase)
            {
                _canRequestPhase = false;
                return new(kind, body);
            }
            int phase = BinaryPrimitives.ReadInt32LittleEndian(body);
            if (phases == null || (uint)phase >= phases.Count)
                throw new InvalidDataException("Unknown isolated weight group.");
            await phases.LoadAsync(phase, ct).ConfigureAwait(false);
            await SendAsync(kind, body, ct).ConfigureAwait(false);
        }
    }

    internal void RequestPhase(int phase, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(phase);
        Span<byte> ordinal = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(ordinal, phase);
        byte[] ack = Exchange(MessageKind.LoadWeightPhase, ordinal, ordinal.Length, ct);
        if (!ordinal.SequenceEqual(ack)) throw new InvalidDataException("Weight group acknowledgement mismatch.");
    }

    // CompletionText evaluates stop sequences synchronously. Share the RPC order with any pipelined stage
    // calls. A cancelled session closes the Windows job and its pipes, including blocking reads here.
    internal SemaphoreSlim Order { get; } = new(1, 1);

    internal byte[] Exchange(MessageKind kind, ReadOnlySpan<byte> payload, int maxBytes, CancellationToken ct)
    {
        if (payload.Length > maxBytes) throw new InvalidDataException("Isolated request exceeds the job memory budget.");
        Order.Wait(ct);
        try
        {
            _header[0] = (byte)kind;
            BinaryPrimitives.WriteInt32LittleEndian(_header.AsSpan(1), payload.Length);
            output.Write(_header);
            if (!payload.IsEmpty) output.Write(payload);
            output.Flush();
            input.ReadExactly(_header);
            int length = BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(1));
            if (_header[0] != (byte)kind || length < 0 || length > maxBytes)
                throw new InvalidDataException("Invalid isolated decoder reply.");
            byte[] body = GC.AllocateUninitializedArray<byte>(length);
            input.ReadExactly(body);
            return body;
        }
        finally { Order.Release(); }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask; // Streams belong to the job/process.
}
