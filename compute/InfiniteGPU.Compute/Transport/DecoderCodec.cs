using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.Compute.Transport;

/// <summary>Fixed little-endian header. Only exact BF16 bit patterns qualify for lossless half-width transport.</summary>
public static class DecoderCodec
{
    private const int HeaderSize = 48;
    private const byte SkipProjection = 1;
    private const byte PackedBFloat = 2;

    public static byte[] Encode(DecoderRequest request, bool compact = false) => Encode(request, compact, false).Buffer;
    public static byte[] Encode(DecoderReply reply, float workMilliseconds = 0, bool compact = false)
        => Encode(reply, workMilliseconds, compact, false).Buffer;

    public static async ValueTask<int> SendRequestAsync(IMessageChannel channel, DecoderRequest request, bool compact, CancellationToken ct)
    {
        using var packet = Encode(request, compact, true);
        await channel.SendAsync(MessageKind.Execute, packet.Memory, ct).ConfigureAwait(false);
        return packet.Length;
    }

    public static async ValueTask SendReplyAsync(IMessageChannel channel, DecoderReply reply, float workMilliseconds,
        bool compact, CancellationToken ct)
    {
        using var packet = Encode(reply, workMilliseconds, compact, true);
        await channel.SendAsync(MessageKind.Result, packet.Memory, ct).ConfigureAwait(false);
    }

    private readonly struct Packet(int length, bool rent) : IDisposable
    {
        public int Length => length;
        public byte[] Buffer { get; } = rent ? ArrayPool<byte>.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
        public ReadOnlyMemory<byte> Memory => Buffer.AsMemory(0, length);
        public void Dispose()
        {
            if (rent)
            {
                Buffer.AsSpan(0, length).Clear();
                ArrayPool<byte>.Shared.Return(Buffer);
            }
        }
    }

    private static Packet Encode(DecoderRequest request, bool compact, bool rent)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Little endian is required.");
        request.ValidatePacking();
        if (request.SkipProjection && request.Op != DecoderOp.Decode) throw new InvalidDataException("Invalid projection flag.");
        bool packed = compact && ActivationCodec.CanPack(request.Activations);
        int tokenBytes = checked((request.Tokens?.Length ?? 0) * sizeof(int));
        int activationBytes = checked((request.Activations?.Length ?? 0) * (packed ? 2 : 4));
        int checkpointBytes = request.Checkpoint?.Length ?? 0;
        var segments = request.SequenceLengths?.Length ?? 0;
        var packet = new Packet(checked(HeaderSize + tokenBytes + activationBytes + checkpointBytes + segments * sizeof(int)), rent);
        var body = packet.Buffer;
        body[0] = (byte)request.Op;
        request.Session.TryWriteBytes(body.AsSpan(1));
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(17), request.Version);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(21), request.Position);
        BinaryPrimitives.WriteDoubleLittleEndian(body.AsSpan(25), request.StepSize);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(33), (ushort)segments);
        body[35] = (byte)((request.SkipProjection ? SkipProjection : 0) | (packed ? PackedBFloat : 0));
        WriteLengths(body, tokenBytes, activationBytes, checkpointBytes);
        MemoryMarshal.AsBytes(request.Tokens.AsSpan()).CopyTo(body.AsSpan(HeaderSize));
        ActivationCodec.Write(request.Activations, body.AsSpan(HeaderSize + tokenBytes, activationBytes), packed);
        request.Checkpoint.AsSpan().CopyTo(body.AsSpan(HeaderSize + tokenBytes + activationBytes));
        MemoryMarshal.AsBytes(request.SequenceLengths.AsSpan())
            .CopyTo(body.AsSpan(HeaderSize + tokenBytes + activationBytes + checkpointBytes));
        return packet;
    }

    public static DecoderRequest ReadRequest(ReadOnlySpan<byte> body, int decodedLimit = int.MaxValue)
    {
        var (ids, floats, bytes, segments, packed) = Lengths(body, decodedLimit);
        var op = (DecoderOp)body[0];
        bool skip = (body[35] & SkipProjection) != 0;
        if (!Enum.IsDefined(op) || skip && op != DecoderOp.Decode)
            throw new InvalidDataException("Unknown operation or projection flag.");
        var request = new DecoderRequest(op, new Guid(body.Slice(1, 16)), BinaryPrimitives.ReadInt32LittleEndian(body[21..]),
            BinaryPrimitives.ReadInt32LittleEndian(body[17..]),
            ids == 0 ? null : MemoryMarshal.Cast<byte, int>(body.Slice(HeaderSize, ids)).ToArray(),
            ActivationCodec.Read(body.Slice(HeaderSize + ids, floats), packed),
            BinaryPrimitives.ReadDoubleLittleEndian(body[25..]),
            bytes == 0 ? null : body.Slice(HeaderSize + ids + floats, bytes).ToArray(),
            segments == 0 ? null : MemoryMarshal.Cast<byte, int>(body[^segments..]).ToArray(), skip);
        request.ValidatePacking();
        return request;
    }

    private static Packet Encode(DecoderReply reply, float workMilliseconds, bool compact, bool rent)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Little endian is required.");
        bool packed = compact && ActivationCodec.CanPack(reply.Activations);
        int floats = checked((reply.Activations?.Length ?? 0) * (packed ? 2 : 4));
        int bytes = reply.Checkpoint?.Length ?? 0;
        var packet = new Packet(checked(HeaderSize + floats + bytes), rent);
        var body = packet.Buffer;
        BinaryPrimitives.WriteInt32LittleEndian(body, reply.Version);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), reply.TokenId);
        BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(8), reply.Score);
        BinaryPrimitives.WriteDoubleLittleEndian(body.AsSpan(12), reply.Loss);
        BinaryPrimitives.WriteDoubleLittleEndian(body.AsSpan(20), reply.SquaredNorm);
        BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(28), workMilliseconds);
        body.AsSpan(32, 3).Clear();
        body[35] = packed ? PackedBFloat : (byte)0;
        WriteLengths(body, 0, floats, bytes);
        ActivationCodec.Write(reply.Activations, body.AsSpan(HeaderSize, floats), packed);
        reply.Checkpoint.AsSpan().CopyTo(body.AsSpan(HeaderSize + floats));
        return packet;
    }

    public static DecoderReply ReadReply(ReadOnlySpan<byte> body) => ReadReply(body, out _);

    public static DecoderReply ReadReply(ReadOnlySpan<byte> body, out float workMilliseconds, int decodedLimit = int.MaxValue)
    {
        var (ids, floats, bytes, segments, packed) = Lengths(body, decodedLimit);
        workMilliseconds = BinaryPrimitives.ReadSingleLittleEndian(body[28..]);
        if (ids != 0 || segments != 0 || (body[35] & SkipProjection) != 0)
            throw new InvalidDataException("Unexpected token payload in reply.");
        return new(BinaryPrimitives.ReadInt32LittleEndian(body),
            ActivationCodec.Read(body.Slice(HeaderSize, floats), packed),
            BinaryPrimitives.ReadInt32LittleEndian(body[4..]), BinaryPrimitives.ReadSingleLittleEndian(body[8..]),
            BinaryPrimitives.ReadDoubleLittleEndian(body[12..]), BinaryPrimitives.ReadDoubleLittleEndian(body[20..]),
            bytes == 0 ? null : body[^bytes..].ToArray());
    }

    private static void WriteLengths(Span<byte> body, int ids, int floats, int bytes)
    {
        BinaryPrimitives.WriteInt32LittleEndian(body[36..], ids);
        BinaryPrimitives.WriteInt32LittleEndian(body[40..], floats);
        BinaryPrimitives.WriteInt32LittleEndian(body[44..], bytes);
    }

    private static (int, int, int, int, bool) Lengths(ReadOnlySpan<byte> body, int decodedLimit)
    {
        if (!BitConverter.IsLittleEndian || body.Length < HeaderSize) throw new InvalidDataException("Missing packet header.");
        int ids = BinaryPrimitives.ReadInt32LittleEndian(body[36..]);
        int floats = BinaryPrimitives.ReadInt32LittleEndian(body[40..]);
        int bytes = BinaryPrimitives.ReadInt32LittleEndian(body[44..]);
        var segments = BinaryPrimitives.ReadUInt16LittleEndian(body[33..]) * sizeof(int);
        bool packed = (body[35] & PackedBFloat) != 0;
        if ((body[35] & ~(SkipProjection | PackedBFloat)) != 0 || packed && floats == 0 ||
            (long)body.Length + (packed ? floats : 0) > decodedLimit ||
            ids < 0 || floats < 0 || bytes < 0 || ids % 4 != 0 || floats % (packed ? 2 : 4) != 0 ||
            segments > DecoderRequest.MaxPackedSequences * sizeof(int) ||
            (long)ids + floats + bytes + segments != body.Length - HeaderSize)
            throw new InvalidDataException("Invalid decoder packet lengths.");
        return (ids, floats, bytes, segments, packed);
    }
}
