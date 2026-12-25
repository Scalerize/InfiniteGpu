using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

/// <summary>FP32 activation lookup inspired by T-MAC (arXiv:2407.00088). The owned stage
/// buffer includes the table, parameters and verification vector. No activation quantization.</summary>
internal readonly ref partial struct GgmlTable
{
    private readonly GgmlTableLayout _layout;
    private readonly Span<byte> _indices;
    private readonly Span<float> _scale, _offset, _table, _sum;
    internal Span<float> Verification { get; }

    internal GgmlTable(GgmlTableLayout layout, Span<byte> buffer)
    {
        if (!GgmlTableLayout.Supports(layout.Type) || layout.Rows <= 0 ||
            layout.Rows % GgmlTableLayout.Lanes != 0 || layout.Columns <= 0 ||
            layout.Columns % GgmlBlock.For(layout.Type).Elements != 0 || layout.Bytes > buffer.Length)
            throw new ArgumentException("Incompatible bit-plane workspace.");
        _layout = layout;
        int indices = checked((int)layout.IndexBytes);
        int scales = checked((int)layout.ScaleCount);
        int elements = checked(layout.Columns / 4 * GgmlTableLayout.Lanes);
        _indices = buffer[..indices];
        var floats = MemoryMarshal.Cast<byte, float>(buffer[indices..]);
        _scale = floats[..scales];
        _offset = floats.Slice(scales, scales);
        _table = floats.Slice(2 * scales, elements);
        _sum = floats.Slice(2 * scales + elements, layout.Columns / layout.Group);
        Verification = floats.Slice(2 * scales + elements + _sum.Length, layout.Rows);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Pack(ReadOnlySpan<byte> packed, CancellationToken cancellation = default)
    {
        int lanes = GgmlTableLayout.Lanes, pairs = _layout.Pairs, width = _layout.Columns, group = _layout.Group;
        var block = GgmlBlock.For(_layout.Type);
        int blocks = width / block.Elements;
        if (packed.Length != (long)_layout.Rows * blocks * block.Bytes) throw GgufHeader.Invalid();
        for (int row = 0; row < _layout.Rows; row++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int b = 0; b < blocks; b++)
            {
                var bytes = packed.Slice((row * blocks + b) * block.Bytes, block.Bytes);
                for (int g = 0; g < block.Elements / group; g++)
                {
                    int column = b * block.Elements + g * group;
                    int at = row / lanes * width + column;
                    int scaleIndex = at / group * lanes + row % lanes;
                    var (d, offset) = Scale(bytes, g);
                    _scale[scaleIndex] = d;
                    _offset[scaleIndex] = offset;
                    for (int j = 0; j < group; j += 8)
                    {
                        int i = g * group + j;
                        int index, shift;
                        if (_layout.Type == GgmlType.Q4_0)
                            (index, shift) = (2 + i % 16, i / 16 * 4);
                        else if (_layout.Type == GgmlType.Q4_K)
                            (index, shift) = (16 + i / 64 * 32 + i % 32, i / 32 % 2 * 4);
                        else
                            (index, shift) = (16 + i / 128 * 32 + i % 32, i / 32 % 4 * 2);
                        ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(bytes[index..]) >> shift;
                        int first = (at + j) / 4 * pairs * lanes + row % lanes;
                        StorePair(raw, first, lanes * pairs);
                        if (pairs == 2) StorePair(raw >> 2, first + lanes, lanes * pairs);
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void StorePair(ulong raw, int index, int stride)
    {
        // Extract two bit planes over eight values. Four adjacent activations form one
        // four-bit index, with two indices per byte.
        uint a = (uint)Bmi2.X64.ParallelBitExtract(raw, 0x0101010101010101UL);
        uint b = (uint)Bmi2.X64.ParallelBitExtract(raw, 0x0202020202020202UL);
        uint masks = (a & 15) | ((b & 15) << 4) | ((a & 240) << 4) | ((b & 240) << 8);
        if (!GgmlTableLayout.Wide) masks ^= ((masks & 0x8888u) >> 3) * 7;
        _indices[index] = (byte)masks;
        _indices[index + stride] = (byte)(masks >> 8);
    }

    private (float Scale, float Offset) Scale(ReadOnlySpan<byte> bytes, int g)
    {
        if (_layout.Type == GgmlType.Q2_K)
        {
            float d = GgmlQuantization.Half(bytes[80..]) * (bytes[g] & 15);
            return (d, 1.5f * d - GgmlQuantization.Half(bytes[82..]) * (bytes[g] >> 4));
        }
        float step = GgmlQuantization.Half(bytes);
        if (_layout.Type == GgmlType.Q4_0) return (step, -.5f * step);
        int factor = g < 4 ? bytes[4 + g] & 63 : (bytes[8 + g] & 15) + (bytes[g] >> 6) * 16;
        int min = g < 4 ? bytes[8 + g] & 63 : (bytes[8 + g] >> 4) + (bytes[4 + g] >> 6) * 16;
        float scale = step * factor;
        return (scale, 7.5f * scale - GgmlQuantization.Half(bytes[2..]) * min);
    }
}
