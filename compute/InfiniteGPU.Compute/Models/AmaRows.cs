using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Compute.Models;

/// <summary>Lossless high-byte decoding. The 4 × 256 matrix group layout is
/// described by amafloat-torch flat.cu and amafloat-core hgemv.rs at
/// d208609efd59dc9052a52b19183328f0b341a1f9. Decode only intersecting slices.</summary>
internal sealed class AmaRows : IMatrixRows
{
    private readonly AmaProjection _projection;
    private readonly SafeFileHandle _file;
    private readonly ushort[] _lookup = new ushort[256];
    private readonly long _payload;
    private AmaLayout Layout => _projection.Layout;
    public int Rows => Layout.Rows;
    public int Columns => Layout.Columns;

    internal AmaRows(AmaProjection projection)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException();
        _projection = projection;
        _file = File.OpenHandle(projection.Values.File);
        try
        {
            _payload = (projection.Words.Length - Layout.Align) / sizeof(uint) - AmaLayout.GuardWords;
            if (Index(0) != 0 || Index(Layout.Slices) != _payload) throw AmaLayout.Invalid();
            TensorFile.ReadExactly(_file, MemoryMarshal.AsBytes(_lookup.AsSpan()), projection.Lookup.Offset);
            ValidateTable();
        }
        catch { _file.Dispose(); throw; }
    }

    private uint Index(int slice)
    {
        Span<byte> value = stackalloc byte[sizeof(uint)];
        TensorFile.ReadExactly(_file, value, checked(_projection.Index.Offset + sizeof(uint) * (long)slice));
        return BinaryPrimitives.ReadUInt32LittleEndian(value);
    }

    private void ValidateTable()
    {
        // Canonical codes are ordered by length, then symbol. A table with
        // just one 1-bit symbol leaves the right half unassigned.
        Span<bool> seen = stackalloc bool[256];
        seen.Clear();
        int last = 0;
        for (int i = 0; i < _lookup.Length;)
        {
            int value = _lookup[i], bits = value & 255, symbol = value >> 8;
            if (i == 128 && last >> 8 == 1 && !_lookup.AsSpan(i).ContainsAnyExcept((ushort)0)) break;
            if (bits is < 1 or > 8 || seen[symbol] || bits * 256 + symbol <= last) throw AmaLayout.Invalid();
            last = bits * 256 + symbol;
            seen[symbol] = true;
            int count = 1 << (8 - bits);
            if (i > _lookup.Length - count || _lookup.AsSpan(i, count).ContainsAnyExcept((ushort)value))
                throw AmaLayout.Invalid();
            i += count;
        }
    }

    public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
    {
        if (first < 0 || count < 0 || first > Rows - count || target.Length != (long)count * Columns)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return;
        long from = (long)first * Columns;
        long end = from + target.Length;
        const int group = AmaLayout.ValuesPerGroup;
        int slice = checked((int)(((from / group + 1) * Layout.Slices - 1) / Layout.Groups));
        uint start = Index(slice);
        for (; slice < Layout.Slices; ++slice)
        {
            cancellation.ThrowIfCancellationRequested();
            long begin = (long)slice * Layout.Groups / Layout.Slices;
            if (begin * group >= end) break;
            int groups = (int)(((long)slice + 1) * Layout.Groups / Layout.Slices - begin);
            uint stop = Index(slice + 1);
            if (stop > _payload || start % AmaLayout.Lanes != 0 || stop % AmaLayout.Lanes != 0 ||
                stop < (long)start + 2 * AmaLayout.Lanes || stop > (long)start + 2 * groups * AmaLayout.Lanes)
                throw AmaLayout.Invalid();
            long low = Math.Max(from, begin * group);
            int length = (int)(Math.Min(end, (begin + groups) * group) - low);
            int bytes = checked((int)(stop - start) * sizeof(uint));
            byte[] rented = ArrayPool<byte>.Shared.Rent(bytes + length);
            try
            {
                var words = rented.AsSpan(0, bytes);
                var tail = rented.AsSpan(bytes, length);
                TensorFile.ReadExactly(_file, words, checked(_projection.Words.Offset + Layout.Align + start * 4L));
                TensorFile.ReadExactly(_file, tail, checked(_projection.Values.Offset + low));
                Decode(MemoryMarshal.Cast<byte, uint>(words), tail, (int)(low - begin * group),
                    target.Slice((int)(low - from), length));
            }
            finally { ArrayPool<byte>.Shared.Return(rented); }
            start = stop;
        }
    }

    private void Decode(ReadOnlySpan<uint> words, ReadOnlySpan<byte> low, int skip, Span<float> output)
    {
        const int lanes = AmaLayout.Lanes;
        bool half = Layout.Half;
        for (int lane = 0; lane < lanes; ++lane)
        {
            ulong buffer = (ulong)words[lane] << 32 | words[lane + lanes];
            int available = 64, next = lane + 2 * lanes;
            for (int i = lane * 8 - skip; i < output.Length; i += AmaLayout.ValuesPerGroup)
            {
                for (int j = 0; j < 8 && i + j < output.Length; j++)
                {
                    if (available < 8 && next < words.Length)
                    {
                        buffer |= (ulong)words[next] << (32 - available);
                        next += lanes;
                        available += 32;
                    }
                    int entry = _lookup[(int)(buffer >> 56)];
                    int bits = entry & 255;
                    if (bits < 1 || bits > available) throw AmaLayout.Invalid();
                    buffer <<= bits;
                    available -= bits;
                    int at = i + j;
                    if (at < 0) continue;
                    int value = (entry & 0xff00) | low[at];
                    output[at] = half ? (float)BitConverter.UInt16BitsToHalf((ushort)value)
                        : BitConverter.Int32BitsToSingle(value << 16);
                }
            }
        }
    }

    public void Dispose() => _file.Dispose();
}
