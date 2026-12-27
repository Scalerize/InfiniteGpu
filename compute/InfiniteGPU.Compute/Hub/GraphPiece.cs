using System.Buffers;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>A range on the wire and the dense slice it fills. The only possible overread
/// at a cut through a quantized row is the rest of its two boundary blocks.</summary>
internal readonly record struct GraphPiece(string Location, long Start, Memory<byte> Target,
    GgmlType? Encoding = null, int Skip = 0)
{
    internal int TransferBytes
    {
        get
        {
            if (Encoding is not { } type) return Target.Length;
            var block = GgmlBlock.For(type);
            return checked((int)(((long)Target.Length / sizeof(float) + Skip + block.Elements - 1) /
                block.Elements * block.Bytes));
        }
    }

    internal async ValueTask FillAsync(Func<Memory<byte>, ValueTask> read, CancellationToken ct)
    {
        if (Encoding is not { } type)
        {
            await read(Target).ConfigureAwait(false);
            return;
        }

        // Reuse a small buffer throughout the read. The output is the final protobuf itself.
        var block = GgmlBlock.For(type);
        int blocks = (64 << 10) / block.Bytes;
        int remaining = TransferBytes;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(Math.Min(remaining, blocks * block.Bytes));
        try
        {
            int skip = Skip;
            var destination = Target;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int take = Math.Min(remaining, blocks * block.Bytes);
                var packed = scratch.AsMemory(0, take);
                await read(packed).ConfigureAwait(false);
                int bytes = Math.Min(destination.Length, (take / block.Bytes * block.Elements - skip) * sizeof(float));
                Unpack(type, block, packed.Span, skip, destination.Span[..bytes]);
                destination = destination[bytes..];
                remaining -= take;
                skip = 0;
            }
            if (!destination.IsEmpty) throw TensorSource.Invalid();
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }
    }

    internal void CopyFrom(ReadOnlySpan<byte> source)
    {
        var packed = source.Slice(checked((int)Start), TransferBytes);
        if (Encoding is { } type) Unpack(type, GgmlBlock.For(type), packed, Skip, Target.Span);
        else packed.CopyTo(Target.Span);
    }

    private static void Unpack(GgmlType type, GgmlBlock block, ReadOnlySpan<byte> packed,
        int skip, Span<byte> target)
    {
        var output = MemoryMarshal.Cast<byte, float>(target);
        Span<float> boundary = stackalloc float[block.Elements];
        if (skip > 0)
        {
            GgmlQuantization.Unpack(type, packed[..block.Bytes], boundary);
            int length = Math.Min(output.Length, block.Elements - skip);
            boundary.Slice(skip, length).CopyTo(output);
            output = output[length..];
            packed = packed[block.Bytes..];
        }
        int complete = output.Length / block.Elements;
        if (complete != 0)
        {
            int bytes = complete * block.Bytes, values = complete * block.Elements;
            GgmlQuantization.Unpack(type, packed[..bytes], output[..values]);
            output = output[values..];
            packed = packed[bytes..];
        }
        if (output.IsEmpty)
        {
            if (!packed.IsEmpty) throw TensorSource.Invalid();
            return;
        }
        GgmlQuantization.Unpack(type, packed, boundary);
        boundary[..output.Length].CopyTo(output);
    }
}
