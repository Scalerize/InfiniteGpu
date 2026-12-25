namespace InfiniteGPU.Compute.Models;

public sealed partial class BlockMatrixReader
{
    // One contiguous run in the source buffer, with the scale and optional bias
    // planes starting after all packed value rows. A sub-tile only borrows spans.
    private readonly ref struct Tile(BlockMatrixReader source, byte[] buffer, int height, int first, int count)
    {
        internal readonly Span<byte> Values = buffer.AsSpan(first * source._packedBytes, count * source._packedBytes);
        internal readonly Span<byte> Scales = buffer.AsSpan(height * source._packedBytes +
            first * source._factorBytes, count * source._factorBytes);
        internal readonly Span<byte> Biases = source._biases == null ? default :
            buffer.AsSpan(height * (source._packedBytes + source._factorBytes) +
                first * source._factorBytes, count * source._factorBytes);
    }

    internal void UnpackRows(byte[] buffer, int height, int offset, int rows, Span<float> target, Span<ushort> reduced) =>
        DecodeTile(new(this, buffer, height, offset, rows), 0, rows, target, reduced);
}
