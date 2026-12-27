using System.Buffers.Binary;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Transport;

/// <summary>One dedicated, ordered link per pair. A sealed assignment fixes
/// every allocation before either side reads a tensor body. Ticks are checked
/// by both denoisers against their locally reconstructed schedules.</summary>
public sealed class GuidanceWire
{
    // One frame stays below the large-object-heap threshold. Prefixes use
    // fixed offsets, with no arbitrary strings, references or opaque fields.
    public const int FrameBytes = 64 * 1024;
    public const int HeaderBytes = 96;
    private const int ClockOffset = HeaderBytes - 2 * sizeof(int);
    private readonly PipelineGuidance _profile;
    private readonly Guid _scope;

    public GuidanceWire(PipelineGuidance profile, Guid scope, long maximumBytes)
    {
        if (scope == Guid.Empty) throw new InvalidDataException("A guidance pair requires a fresh assignment.");
        Validate(profile, maximumBytes);
        _scope = scope;
        _profile = profile;
    }

    // A worker and its host each retain at most one frame per direction.
    // Account for contiguous copies of a prompt or latent during export.
    public static long Workspace(PipelineGuidance profile) =>
        checked(8L * FrameBytes + Math.Max(profile.LatentBytes, profile.PromptBytes));

    // The existing direct channel accepts only Execute, Result and its own
    // terminal Finish. Each tensor fragment is acknowledged before the next
    // send. With a header in flight this fits the channel's two-frame credit.
    public static long Fragments(PipelineGuidance profile)
    {
        static long Parts(long bytes) => 1 + (bytes - 1) / FrameBytes;
        return checked(Parts(profile.PromptBytes) + 2L * (profile.End - profile.First) * Parts(profile.LatentBytes));
    }

    // The last credit for one tensor and the next header can both be in
    // flight. The receiver acknowledges the header before the first body.
    public static long Acknowledgements(PipelineGuidance profile) =>
        checked(Fragments(profile) + 1L + 2L * (profile.End - profile.First));

    public static long Validate(PipelineGuidance profile, long maximumBytes)
    {
        profile.Validate(maximumBytes);
        long total = checked(profile.PayloadBytes + Acknowledgements(profile) + 17 +
            HeaderBytes * (5L + 2L * (profile.End - profile.First)));
        if (total > maximumBytes) throw new InvalidDataException("Guidance exceeds the activation budget.");
        return total;
    }

    public int BodyBytes(MessageKind kind) => kind switch
    {
        MessageKind.Execute or MessageKind.Result => (int)_profile.LatentBytes,
        MessageKind.Begin => (int)_profile.PromptBytes,
        MessageKind.Ready or MessageKind.Finish or MessageKind.Completed => 0,
        _ => throw new InvalidDataException("Unexpected guidance operation.")
    };

    public byte[] Header(MessageKind kind, int iteration, int clock)
    {
        var p = _profile;
        long scale = BitConverter.DoubleToInt64Bits(p.Scale);
        ReadOnlySpan<int> values =
        [
            p.Version, p.Block, p.Steps, p.First, p.End, p.Channels, p.Frames, p.Height, p.Width,
            p.TemporalFirst ? 1 : 0, (p.Image ? 1 : 0) | (p.Required ? 2 : 0), p.TextLength, p.TextWidth,
            (int)scale, (int)(scale >> 32), (int)kind, iteration, clock, BodyBytes(kind)
        ];
        byte[] bytes = new byte[HeaderBytes];
        "IGCG"u8.CopyTo(bytes);
        _scope.TryWriteBytes(bytes.AsSpan(4, 16));
        for (int i = 0; i < values.Length; ++i)
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20 + i * sizeof(int)), values[i]);
        return bytes;
    }

    public int Check(Message message, MessageKind expected, int iteration, int? clock)
    {
        if (message.Kind != expected || message.Body.Length != HeaderBytes)
            throw new InvalidDataException("Unexpected guidance message.");
        int tick = clock ?? BinaryPrimitives.ReadInt32LittleEndian(message.Body.AsSpan(ClockOffset));
        if (tick < 0 || !message.Body.AsSpan().SequenceEqual(Header(expected, iteration, tick)))
            throw new InvalidDataException("Guidance session, geometry or clock mismatch.");
        return tick;
    }

    public static ReadOnlyMemory<byte> Chunk(Message message, int bytes)
    {
        if (message.Kind != MessageKind.Block || bytes is <= 0 or > FrameBytes || message.Body.Length != bytes)
            throw new InvalidDataException("Unexpected guidance tensor fragment.");
        return message.Body;
    }

    /// <summary>The desktop host proxies a fixed script between its local
    /// AppContainer and an authenticated direct connection. Neither worker
    /// chooses the direction, count, size or recipients of any transfer.</summary>
    public async Task BridgeAsync(bool negative, IMessageChannel local, IMessageChannel remote,
        CancellationToken ct, Func<bool>? enabled = null)
    {
        CheckConsent();
        var ready = await local.ReceiveAsync(HeaderBytes, ct);
        Check(ready, MessageKind.Ready, _profile.First, negative ? 1 : 0);
        // Both children must have consumed the JSON job and sent Ready before
        // the host writes binary frames to their otherwise text-only pipes.
        CheckConsent();
        if (!negative) await remote.SendAsync(MessageKind.Execute, ready.Body, ct);
        var peer = await remote.ReceiveAsync(HeaderBytes, ct);
        peer.Ensure(negative ? MessageKind.Execute : MessageKind.Result);
        Check(new(MessageKind.Ready, peer.Body), MessageKind.Ready, _profile.First, negative ? 0 : 1);
        CheckConsent();
        if (negative) await remote.SendAsync(MessageKind.Result, ready.Body, ct);
        await local.SendAsync(MessageKind.Ready, peer.Body, ct);

        await Forward(false, MessageKind.Begin, _profile.First, 0);
        for (int step = _profile.First; step < _profile.End; ++step)
        {
            int clock = await Forward(false, MessageKind.Execute, step, null);
            await Forward(true, MessageKind.Result, step, clock);
        }
        await Forward(false, MessageKind.Finish, _profile.End, 0);
        await Forward(true, MessageKind.Completed, _profile.End, 0);

        void CheckConsent()
        {
            ct.ThrowIfCancellationRequested();
            if (enabled?.Invoke() == false)
                throw new InvalidDataException("Direct guidance was disabled during the assignment.");
        }

        async Task<int> Forward(bool reply, MessageKind kind, int index, int? tick)
        {
            ct.ThrowIfCancellationRequested();
            bool send = negative == reply;
            var from = send ? local : remote;
            var to = send ? remote : local;
            var direction = reply ? MessageKind.Result : MessageKind.Execute;
            var acknowledgement = reply ? MessageKind.Execute : MessageKind.Result;
            var header = await from.ReceiveAsync(HeaderBytes, ct);
            header.Ensure(send ? kind : direction);
            int actual = Check(new(kind, header.Body), kind, index, tick);
            CheckConsent();
            await to.SendAsync(send ? direction : kind, header.Body, ct);
            int remaining = BodyBytes(kind);
            if (remaining > 0) await AcknowledgeAsync();
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int size = Math.Min(FrameBytes, remaining);
                var frame = await from.ReceiveAsync(size, ct);
                frame.Ensure(send ? MessageKind.Block : direction);
                var part = Chunk(new(MessageKind.Block, frame.Body), size);
                CheckConsent();
                await to.SendAsync(send ? direction : MessageKind.Block, part, ct);
                await AcknowledgeAsync();
                remaining -= size;
            }
            return actual;

            async Task AcknowledgeAsync()
            {
                if (send)
                {
                    var granted = await remote.ReceiveAsync(1, ct);
                    if (granted.Kind != acknowledgement || granted.Body is not [1])
                        throw new InvalidDataException("A guidance fragment was not accepted.");
                }
                else await remote.SendAsync(acknowledgement, Credit, ct);
            }
        }
    }

    // The host releases its single-use receipt only after the two isolated
    // workers have finished and the assigned output has been validated.
    public async Task SealAsync(IMessageChannel peer, Guid receipt, CancellationToken ct)
    {
        if (GuidanceSeat.Session(receipt) != _scope)
            throw new InvalidDataException("A guidance receipt belongs to a different lease.");
        await peer.SendAsync(MessageKind.Execute, receipt.ToByteArray(), ct);
        var accepted = await peer.ReceiveAsync(1, ct);
        if (accepted.Kind != MessageKind.Result || accepted.Body is not [1])
            throw new InvalidDataException("A guidance receipt was refused.");
        await peer.SendAsync(MessageKind.Finish, ReadOnlyMemory<byte>.Empty, ct);
    }

    public async Task ConfirmAsync(IMessageChannel peer, Func<Guid, CancellationToken, Task<bool>> confirm,
        CancellationToken ct)
    {
        var proof = await peer.ReceiveAsync(16, ct);
        if (proof.Kind != MessageKind.Execute || proof.Body.Length != 16)
            throw new InvalidDataException("Invalid direct guidance receipt.");
        var receipt = new Guid(proof.Body);
        if (GuidanceSeat.Session(receipt) != _scope || !await confirm(receipt, ct))
            throw new InvalidDataException("A guidance result was not accepted.");
        await peer.SendAsync(MessageKind.Result, Credit, ct);
        (await peer.ReceiveAsync(0, ct)).Ensure(MessageKind.Finish);
    }

    private static readonly byte[] Credit = [1];
}
