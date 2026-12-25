using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace InfiniteGPU.Compute.Models;

/// <summary>Four groups of eight coefficients share up to two scales. Bits in Signs negate the
/// corresponding lane. IQ1's signed offsets are folded into its integer codes, in eighths.</summary>
internal readonly record struct ImportanceGroup(ulong A, ulong B, ulong C, ulong D, uint Signs, float Low, float High)
{
    internal void Write(Span<float> output)
    {
        WriteEight(A, Signs, Low, output);
        WriteEight(B, Signs >> 8, Low, output[8..]);
        WriteEight(C, Signs >> 16, High, output[16..]);
        WriteEight(D, Signs >> 24, High, output[24..]);
    }

    private static void WriteEight(ulong codes, uint signs, float scale, Span<float> output)
    {
        for (int i = 0; i < 8; i++)
        {
            int value = unchecked((sbyte)codes);
            output[i] = scale * ((signs & 1) == 0 ? value : -value);
            codes >>= 8;
            signs >>= 1;
        }
    }
}

/// <summary>Reads one GGML IQ block without materializing dense weights. Both scalar and
/// SIMD projections consume the same indices, signs and per-group scales.</summary>
internal readonly ref struct ImportanceBlock
{
    private readonly GgmlType _type;
    private readonly ReadOnlySpan<byte> _data;
    private readonly float _scale;

    internal ImportanceBlock(GgmlType type, ReadOnlySpan<byte> block)
    {
        _type = type;
        if (type == GgmlType.IQ1_M)
        {
            // Each pair of groups stores four bits of the common half in its high nibble.
            int bits = block[49] >> 4 | block[51] & 0xF0 | (block[53] & 0xF0) << 4 | (block[55] & 0xF0) << 8;
            _scale = GgmlQuantization.HalfBits((ushort)bits);
            _data = block;
        }
        else
        {
            _scale = GgmlQuantization.Half(block);
            _data = block[2..];
        }
    }

    internal ImportanceGroup Read(int group) => _type switch
    {
        GgmlType.IQ2_XXS => Compact(group, false),
        GgmlType.IQ3_XXS => Compact(group, true),
        GgmlType.IQ2_XS => Two(group, true),
        GgmlType.IQ2_S => Two(group, false),
        GgmlType.IQ3_S => Three(group),
        GgmlType.IQ1_S => OneSmall(group),
        GgmlType.IQ1_M => OneMedium(group),
        _ => throw GgufHeader.Invalid()
    };

    // The eighth sign makes even parity in the seven-bit tables.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Parity(uint value)
    {
        uint signs = value & 127;
        return signs | (uint)(BitOperations.PopCount(signs) & 1) << 7;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Eight(ReadOnlySpan<byte> grid, int index) =>
        BinaryPrimitives.ReadUInt64LittleEndian(grid[(index * 8)..]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Join(ReadOnlySpan<byte> grid, int low, int high) =>
        BinaryPrimitives.ReadUInt32LittleEndian(grid[(low * 4)..]) |
        (ulong)BinaryPrimitives.ReadUInt32LittleEndian(grid[(high * 4)..]) << 32;

    private ImportanceGroup Compact(int group, bool three)
    {
        var codes = _data[(group * 8)..];
        int offset = three ? 64 + group * 4 : group * 8 + 4;
        uint word = BinaryPrimitives.ReadUInt32LittleEndian(_data[offset..]);
        uint signs = Parity(word) | Parity(word >> 7) << 8 | Parity(word >> 14) << 16 | Parity(word >> 21) << 24;
        float d = _scale * (1 + 2 * (word >> 28)) * (three ? 0.25f : 0.125f);
        if (three)
        {
            var grid = ImportanceGrids.ThreeXxs;
            return new(Join(grid, codes[0], codes[1]), Join(grid, codes[2], codes[3]),
                Join(grid, codes[4], codes[5]), Join(grid, codes[6], codes[7]), signs, d, d);
        }
        var pairs = ImportanceGrids.TwoXxs;
        return new(Eight(pairs, codes[0]), Eight(pairs, codes[1]), Eight(pairs, codes[2]), Eight(pairs, codes[3]), signs, d, d);
    }

    private ImportanceGroup Two(int group, bool compact)
    {
        byte scales = _data[(compact ? 64 : 72) + group];
        float low = _scale * (1 + 2 * (scales & 15)) * .125f;
        float high = _scale * (1 + 2 * (scales >> 4)) * .125f;
        if (compact)
        {
            var grid = ImportanceGrids.TwoXs;
            var codes = _data[(8 * group)..];
            uint a = BinaryPrimitives.ReadUInt16LittleEndian(codes);
            uint b = BinaryPrimitives.ReadUInt16LittleEndian(codes[2..]);
            uint c = BinaryPrimitives.ReadUInt16LittleEndian(codes[4..]);
            uint d = BinaryPrimitives.ReadUInt16LittleEndian(codes[6..]);
            uint parity = Parity(a >> 9) | Parity(b >> 9) << 8 | Parity(c >> 9) << 16 | Parity(d >> 9) << 24;
            return new(Eight(grid, (int)a & 511), Eight(grid, (int)b & 511), Eight(grid, (int)c & 511),
                Eight(grid, (int)d & 511), parity, low, high);
        }
        var full = ImportanceGrids.TwoS;
        var indices = _data[(group * 4)..];
        int upper = _data[64 + group];
        uint signs = BinaryPrimitives.ReadUInt32LittleEndian(indices[32..]);
        return new(Eight(full, indices[0] | (upper & 3) << 8), Eight(full, indices[1] | (upper & 12) << 6),
            Eight(full, indices[2] | (upper & 48) << 4), Eight(full, indices[3] | (upper & 192) << 2), signs, low, high);
    }

    private ImportanceGroup Three(int group)
    {
        var grid = ImportanceGrids.ThreeS;
        var codes = _data[(8 * group)..];
        int high = _data[64 + group];
        uint signs = BinaryPrimitives.ReadUInt32LittleEndian(_data[(72 + group * 4)..]);
        int exponent = _data[104 + group / 2] >> ((group & 1) * 4) & 15;
        float d = _scale * (1 + 2 * exponent);
        return new(Join(grid, codes[0] | (high & 1) << 8, codes[1] | (high & 2) << 7),
            Join(grid, codes[2] | (high & 4) << 6, codes[3] | (high & 8) << 5),
            Join(grid, codes[4] | (high & 16) << 4, codes[5] | (high & 32) << 3),
            Join(grid, codes[6] | (high & 64) << 2, codes[7] | (high & 128) << 1), signs, d, d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong One(int low, int high, bool negative)
    {
        ulong raw = Eight(ImportanceGrids.One, low | ((high & 7) << 8));
        // Fold an offset of +/- 1/8 into ternary signed bytes. Five retained bits in each
        // lane leave room for the shift and prevent carries into the next coefficient.
        const ulong five = 0x1f1f1f1f1f1f1f1f;
        const ulong unit = 0x0101010101010101;
        ulong values = raw & five;
        if (!negative) return values << 3 | unit;
        return ((values + five) & five) << 3 | 7 * unit;
    }

    private ImportanceGroup OneSmall(int group)
    {
        var indices = _data[(group * 4)..];
        int high = BinaryPrimitives.ReadUInt16LittleEndian(_data[(32 + group * 2)..]);
        bool negative = (high & 0x8000) != 0;
        float d = _scale * (1 + 2 * (high >> 12 & 7)) * .125f;
        return new(One(indices[0], high, negative), One(indices[1], high >> 3, negative),
            One(indices[2], high >> 6, negative), One(indices[3], high >> 9, negative), 0, d, d);
    }

    private ImportanceGroup OneMedium(int group)
    {
        var indices = _data[(group * 4)..];
        int first = _data[32 + group * 2], second = _data[33 + group * 2];
        int scales = BinaryPrimitives.ReadUInt16LittleEndian(_data[(48 + (group & ~1))..]) >> ((group & 1) * 6);
        float a = _scale * (1 + 2 * (scales & 7)) * .125f;
        float b = _scale * (1 + 2 * (scales >> 3 & 7)) * .125f;
        return new(One(indices[0], first, (first & 8) != 0), One(indices[1], first >> 4, (first & 128) != 0),
            One(indices[2], second, (second & 8) != 0), One(indices[3], second >> 4, (second & 128) != 0), 0, a, b);
    }
}
