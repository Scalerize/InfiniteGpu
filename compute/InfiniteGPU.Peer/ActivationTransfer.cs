using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Peer;

/// <summary>One activation over a dedicated direct connection. Both callers supply the
/// authorized length and digest. They own the channel and must dispose it on exit.</summary>
public static class ActivationTransfer
{
    public const int FrameBytes = 256 * 1024;
    private const int DigestOffset = 5 + sizeof(long);
    private const int ReceiptBytes = 16;

    public static bool IsDirect(IMessageChannel channel) => channel is DirectChannel;

    /// <summary>Send the remaining contents of a caller-owned stream.
    /// No file name or storage grant is sent.</summary>
    public static async Task SendAsync(IMessageChannel channel, Stream source, long bytes, string sha256,
        CancellationToken ct, Guid? receipt = null)
    {
        int payload = receipt.HasValue ? FrameBytes - ReceiptBytes : FrameBytes;
        var header = Describe(channel, bytes, sha256, ct, receipt.HasValue);
        if (!source.CanRead || source.CanSeek && source.Length - source.Position != bytes)
            throw new InvalidDataException("Unexpected activation source length.");

        // The receiver presents the same lease-bound descriptor before any data leaves this host.
        var request = await channel.ReceiveAsync(header.Length, ct);
        request.Ensure(MessageKind.Execute);
        if (!CryptographicOperations.FixedTimeEquals(request.Body, header))
            throw new InvalidDataException("The assigned activation differs on the two peers.");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(payload, bytes) + (FrameBytes - payload));
        try
        {
            long sent = 0, accepted = 0;
            while (accepted < bytes)
            {
                // One credit per receiver queue entry. The final short block also consumes
                // one credit, and there cannot be another block after it.
                while (sent < bytes && sent - accepted < payload * DirectChannel.MessageCredit)
                {
                    ct.ThrowIfCancellationRequested();
                    var block = buffer.AsMemory(0, BlockSize(bytes - sent, payload));
                    await source.ReadExactlyAsync(block, ct);
                    hash.AppendData(block.Span);
                    sent += block.Length;
                    if (sent == bytes)
                    {
                        bool extra = source.CanSeek ? source.Position != source.Length :
                            await source.ReadAsync(header.AsMemory(0, 1), ct) != 0;
                        if (extra)
                            throw new InvalidDataException("Unexpected trailing activation data.");
                        Verify(hash, header);
                        // The last data frame also carries the private receipt. Once those bytes
                        // arrive, even an immediate sender disconnect cannot orphan a valid file.
                        if (receipt is { } challenge)
                        {
                            challenge.TryWriteBytes(buffer.AsSpan(block.Length, ReceiptBytes));
                            block = buffer.AsMemory(0, block.Length + ReceiptBytes);
                        }
                    }
                    await channel.SendAsync(MessageKind.Result, block, ct);
                }

                var ack = await channel.ReceiveAsync(sizeof(long), ct);
                ack.Ensure(MessageKind.Execute);
                accepted += BlockSize(bytes - accepted, payload);
                if (ack.Body.Length != sizeof(long) || BinaryPrimitives.ReadInt64LittleEndian(ack.Body) != accepted)
                    throw new InvalidDataException("Invalid activation acknowledgement.");
            }
            await channel.SendAsync(MessageKind.Finish, default, ct);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    /// <summary>Write a new file at the local caller's path. Never overwrite an existing
    /// destination or retain an unverified partial activation.</summary>
    public static async Task ReceiveAsync(IMessageChannel channel, string destination, long bytes, string sha256,
        CancellationToken ct, Func<Guid, CancellationToken, Task<bool>>? confirm = null,
        TimeSpan? finishTimeout = null)
    {
        int payload = confirm == null ? FrameBytes : FrameBytes - ReceiptBytes;
        var header = Describe(channel, bytes, sha256, ct, confirm != null);
        bool created = false, committed = false;
        try
        {
            await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            created = true;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await channel.SendAsync(MessageKind.Execute, header, ct);
            var ack = new byte[sizeof(long)];
            long written = 0;
            while (written < bytes)
            {
                ct.ThrowIfCancellationRequested();
                int count = BlockSize(bytes - written, payload);
                int length = count + (confirm != null && written + count == bytes ? ReceiptBytes : 0);
                var frame = await channel.ReceiveAsync(length, ct);
                frame.Ensure(MessageKind.Result);
                if (frame.Body.Length != length) throw new InvalidDataException("Invalid activation block length.");
                hash.AppendData(frame.Body.AsSpan(0, count));
                await target.WriteAsync(frame.Body.AsMemory(0, count), ct);
                written += count;
                if (written == bytes)
                {
                    Verify(hash, header);
                    await target.FlushAsync(ct);
                    if (confirm != null)
                    {
                        if (!await confirm(new Guid(frame.Body.AsSpan(count)), ct))
                            throw new InvalidDataException("Activation receipt rejected.");
                        committed = true;
                    }
                }
                BinaryPrimitives.WriteInt64LittleEndian(ack, written);
                await channel.SendAsync(MessageKind.Execute, ack, ct);
            }
            // Once the scheduler has the receipt, a silent sender should only cost a
            // control-message timeout, never another full file-transfer timeout.
            using var finish = committed && finishTimeout.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            if (finish != null) finish.CancelAfter(finishTimeout!.Value);
            (await channel.ReceiveAsync(0, finish?.Token ?? ct)).Ensure(MessageKind.Finish);
        }
        catch (Exception ex) when (committed && !ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            // The producer may disappear immediately after the scheduler accepted our copy.
        }
        catch
        {
            if (created) File.Delete(destination);
            throw;
        }
    }

    private static int BlockSize(long remaining, int payload) => (int)Math.Min(remaining, payload);

    private static byte[] Describe(IMessageChannel channel, long bytes, string sha256, CancellationToken ct, bool signed)
    {
        ct.ThrowIfCancellationRequested();
        if (channel is not DirectChannel { FrameLimit: FrameBytes })
            throw new InvalidOperationException("A dedicated direct activation channel is required.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        var header = new byte[DigestOffset + SHA256.HashSizeInBytes];
        "IGPA"u8.CopyTo(header);
        header[4] = signed ? (byte)2 : (byte)1;
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(5), bytes);
        if (sha256 is not { Length: SHA256.HashSizeInBytes * 2 } ||
            Convert.FromHexString(sha256, header.AsSpan(DigestOffset), out _, out _) != OperationStatus.Done)
            throw new InvalidDataException("Invalid activation digest.");
        return header;
    }

    private static void Verify(IncrementalHash hash, byte[] header)
    {
        Span<byte> actual = stackalloc byte[SHA256.HashSizeInBytes];
        hash.GetHashAndReset(actual);
        if (!CryptographicOperations.FixedTimeEquals(actual, header.AsSpan(DigestOffset)))
            throw new InvalidDataException("The activation failed integrity verification.");
    }
}
