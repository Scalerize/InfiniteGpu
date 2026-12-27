namespace InfiniteGPU.Compute.Transport;

/// <summary>Private AppContainer handles only. Every guidance frame has a size
/// fixed by the assigned geometry. No untrusted length is ever read from the pipe.
/// A single reader and writer alternate turns, including the final acknowledgement.</summary>
public sealed class GuidancePipe(Stream input, Stream output) : IMessageChannel
{
    private readonly byte[] _tag = new byte[1];
    public long SentBytes { get; private set; }
    public long ReceivedBytes { get; private set; }

    public async ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        Validate(kind, bytes.Length);
        _tag[0] = (byte)kind;
        await output.WriteAsync(_tag, ct).ConfigureAwait(false);
        await output.WriteAsync(bytes, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
        SentBytes += 1 + bytes.Length;
    }

    public async ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct)
    {
        await input.ReadExactlyAsync(_tag, ct).ConfigureAwait(false);
        var kind = (MessageKind)_tag[0];
        Validate(kind, maxBytes);
        var body = GC.AllocateUninitializedArray<byte>(maxBytes);
        await input.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        ReceivedBytes += 1 + maxBytes;
        return new(kind, body);
    }

    private static void Validate(MessageKind kind, int bytes)
    {
        bool valid = kind switch
        {
            MessageKind.Block => bytes is > 0 and <= GuidanceWire.FrameBytes,
            MessageKind.Ready or MessageKind.Begin or MessageKind.Execute or MessageKind.Result or
                MessageKind.Finish or MessageKind.Completed => bytes == GuidanceWire.HeaderBytes,
            _ => false
        };
        if (!valid) throw new InvalidDataException("Invalid isolated guidance frame.");
    }

    // The host owns both streams until the ordinary pipeline reply has been read.
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
