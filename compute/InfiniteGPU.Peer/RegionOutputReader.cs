using System.Buffers.Binary;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Peer;

public static class RegionOutputReader
{
    public static bool Accepts(int[] lengths) => lengths.Length is >= 1 and <= 128 &&
        lengths.All(n => n > 0) && lengths.Sum(n => (long)n) <= DirectPacket.MaximumRegionBytes;

    // The graph supplies every size or upper bound. Only the local graph reader
    // can narrow a variable extent after checking its canonical NPY header.
    public static async Task ReadAsync(IMessageChannel peer, int[] lengths, Action<int, byte[]> received,
        Func<bool> enabled, CancellationToken ct, Func<int, ReadOnlyMemory<byte>, int>? measuredLength = null)
    {
        if (lengths.Length <= 128) lengths = (int[])lengths.Clone();
        if (!Accepts(lengths)) throw new InvalidDataException("Invalid direct result sizes.");
        var ack = new byte[sizeof(int)];
        int total = 0;
        for (int i = 0; i < lengths.Length; i++)
        {
            CheckTransfer();
            byte[]? bytes = null;
            int length = lengths[i];
            for (int offset = 0; offset < length;)
            {
                CheckTransfer();
                int count = Math.Min(DirectPacket.Block, length - offset);
                var part = await peer.ReceiveAsync(count, ct).ConfigureAwait(false);
                part.Ensure(MessageKind.Result);
                CheckTransfer();
                if (offset == 0 && measuredLength != null)
                {
                    int actual = measuredLength(i, part.Body);
                    if (actual < 1 || actual > length) throw new InvalidDataException("Unexpected direct result size.");
                    length = actual;
                    count = Math.Min(DirectPacket.Block, actual);
                }
                if (part.Body.Length != count)
                    throw new InvalidDataException("Unexpected direct result.");
                bytes ??= GC.AllocateUninitializedArray<byte>(length);
                part.Body.CopyTo(bytes, offset);
                offset += count;
                total += count;
                if (offset == bytes.Length) received(i, bytes);
                BinaryPrimitives.WriteInt32LittleEndian(ack, total);
                await peer.SendAsync(MessageKind.Execute, ack, ct).ConfigureAwait(false);
            }
        }
        // Keep the receiver alive until the sender has seen the final credit.
        (await peer.ReceiveAsync(0, ct).ConfigureAwait(false)).Ensure(MessageKind.Finish);

        void CheckTransfer()
        {
            ct.ThrowIfCancellationRequested();
            if (!enabled()) throw new OperationCanceledException("Direct transfers are disabled.");
        }
    }
}
