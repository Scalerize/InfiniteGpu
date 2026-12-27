using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace InfiniteGPU.Compute.Models;

/// <summary>Block layouts from GGML. A GGUF variant may mix encodings, even within a single layer.
/// Decode each matrix according to its tensor entry, independently of the checkpoint file name.</summary>
internal static partial class GgmlQuantization
{
    public static void Unpack(GgmlType type, ReadOnlySpan<byte> source, Span<float> destination)
    {
        var block = GgmlBlock.For(type);
        if (!GgmlBlock.IsQuantized(type) || source.Length % block.Bytes != 0 ||
            destination.Length != (long)(source.Length / block.Bytes) * block.Elements)
            throw GgufHeader.Invalid();
        if (type == GgmlType.F8_E4M3)
        {
            BlockMatrixReader.ReadE4M3(source, destination);
            return;
        }
        while (!source.IsEmpty)
        {
            var input = source[..block.Bytes];
            var output = destination[..block.Elements];
            switch (type)
            {
                case GgmlType.Q4_0 or GgmlType.Q4_1 or GgmlType.Q5_0 or GgmlType.Q5_1:
                    Legacy(input, output, type is GgmlType.Q5_0 or GgmlType.Q5_1,
                        type is GgmlType.Q4_1 or GgmlType.Q5_1);
                    break;
                case GgmlType.Q8_0 or GgmlType.Q8_1 or GgmlType.Q8_K:
                    int start = type == GgmlType.Q8_0 ? 2 : 4;
                    float scale = type == GgmlType.Q8_K ? Single(input) : Half(input);
                    for (int i = 0; i < output.Length; i++) output[i] = scale * unchecked((sbyte)input[start + i]);
                    break;
                case GgmlType.Q1_0 or GgmlType.Q2_0: BinaryCodes(input, output, type == GgmlType.Q1_0); break;
                case GgmlType.TQ1_0 or GgmlType.PTQ1_0: TritPlanes(input, output); break;
                case GgmlType.TQ2_0: TwoBitPlanes(input, output); break;
                case GgmlType.IQ1_S or GgmlType.IQ1_M or GgmlType.IQ2_XXS or GgmlType.IQ2_XS
                    or GgmlType.IQ2_S or GgmlType.IQ3_XXS or GgmlType.IQ3_S:
                    var grid = new ImportanceBlock(type, input);
                    for (int group = 0; group < 8; group++) grid.Read(group).Write(output[(32 * group)..]);
                    break;
                case GgmlType.IQ4_NL or GgmlType.IQ4_XS: Nonlinear(input, output); break;
                case GgmlType.Q2_K or GgmlType.Q3_K: SmallK(input, output, type == GgmlType.Q3_K); break;
                case GgmlType.Q4_K or GgmlType.Q5_K: MediumK(input, output, type == GgmlType.Q5_K); break;
                case GgmlType.Q6_K: SixK(input, output); break;
                case GgmlType.MxFp4 or GgmlType.NvFp4: FloatFour(input, output, type == GgmlType.NvFp4); break;
                default: throw new NotSupportedException("Unsupported GGML quantization.");
            }
            source = source[block.Bytes..];
            destination = destination[block.Elements..];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Half(ReadOnlySpan<byte> b) => HalfBits(BinaryPrimitives.ReadUInt16LittleEndian(b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float HalfBits(ushort bits)
    {
        if ((bits & 0x7c00) == 0x7c00) throw GgufHeader.Invalid();
        return (float)BitConverter.UInt16BitsToHalf(bits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Single(ReadOnlySpan<byte> b)
    {
        float value = BinaryPrimitives.ReadSingleLittleEndian(b);
        return float.IsFinite(value) ? value : throw GgufHeader.Invalid();
    }

    // Both four-bit encodings index the E2M1 table in half units. The two smallest
    // E8M0 powers therefore require subnormal FP32 bit patterns.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float MxScale(byte exponent)
    {
        if (exponent == byte.MaxValue) throw GgufHeader.Invalid();
        uint bits = exponent < 2 ? 0x00200000u << exponent : (uint)(exponent - 1) << 23;
        return BitConverter.UInt32BitsToSingle(bits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float NvScale(byte code)
    {
        if (code >= 127) throw GgufHeader.Invalid();
        if (code < 8) return code * (1f / 1024);
        // Move the three mantissa bits into FP32 and rebias the exponent with the half unit.
        return BitConverter.UInt32BitsToSingle((uint)(code + (127 - 7 - 1) * 8) << 20);
    }

    private static void Legacy(ReadOnlySpan<byte> input, Span<float> output, bool fifthBit, bool affine)
    {
        float step = Half(input);
        float minimum = affine ? Half(input[2..]) : 0;
        int zero = affine ? 0 : fifthBit ? 16 : 8;
        uint high = fifthBit ? BinaryPrimitives.ReadUInt32LittleEndian(input[(affine ? 4 : 2)..]) : 0;
        var packed = input[^16..];
        for (int i = 0; i < 16; ++i)
        {
            int bits = packed[i];
            int a = (bits & 15) | (int)(high >> i & 1) << 4;
            int b = (bits >> 4) | (int)(high >> (i + 16) & 1) << 4;
            // Q4_0 and Q5_0 have no offset. Adding +0 would erase the sign of
            // zero from negative scales and change the materialized checkpoint.
            float lower = (a - zero) * step, upper = (b - zero) * step;
            output[i] = affine ? lower + minimum : lower;
            output[i + 16] = affine ? upper + minimum : upper;
        }
    }

    private static void FloatFour(ReadOnlySpan<byte> input, Span<float> output, bool nv)
    {
        int groups = nv ? 4 : 1, half = nv ? 8 : 16;
        var codebook = BlockMatrixReader.HalfUnits;
        for (int group = 0; group < groups; group++)
        {
            float scale = nv ? NvScale(input[group]) : MxScale(input[group]);
            for (int i = 0; i < half; ++i)
            {
                int bits = input[groups + group * half + i];
                int index = group * half * 2 + i;
                output[index] = codebook[bits & 15] * scale;
                output[index + half] = codebook[bits >> 4] * scale;
            }
        }
    }
}
