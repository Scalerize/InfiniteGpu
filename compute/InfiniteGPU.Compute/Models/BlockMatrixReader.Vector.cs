using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

public sealed partial class BlockMatrixReader
{
    private static bool Wide => Vector512.IsHardwareAccelerated && Avx512F.IsSupported;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void DecodeRow<T>(ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales,
        ReadOnlySpan<byte> biases, int row, ref T sink) where T : IGroups, allows ref struct
    {
        var codes = values.Slice(row * _packedBytes, _packedBytes);
        var factors = scales.Slice(row * _factorBytes, _factorBytes);
        if (_matrix.Packing is { Scaled: true } format) ByteGroups(format, codes, factors, ref sink);
        else if (biases.IsEmpty) Decode(_matrix.Encoding, codes, factors, _global, ref sink);
        else AffineGroups(_matrix.Packing!.Value, codes, factors, biases.Slice(row * _factorBytes, _factorBytes), ref sink);
    }

    private void DotRows(ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales, ReadOnlySpan<byte> biases,
        ReadOnlySpan<float> input, Span<float> output)
    {
        for (int i = 0; i < output.Length; i++)
        {
            var dot = new Dot(input);
            DecodeRow(values, scales, biases, i, ref dot);
            output[i] = dot.Sum();
        }
    }

    private void DotPairs(ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales, ReadOnlySpan<byte> biases,
        ReadOnlySpan<float> input, Span<float> first, Span<float> second)
    {
        var x = input[..Columns];
        var y = input[Columns..];
        for (int i = 0; i < first.Length; i++)
        {
            var dot = new DotPair(x, y);
            DecodeRow(values, scales, biases, i, ref dot);
            first[i] = dot.First.Sum();
            second[i] = dot.Second.Sum();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Decode<T>(BlockEncoding encoding, ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales,
        float global, ref T sink) where T : IGroups, allows ref struct
    {
        if (encoding == BlockEncoding.MxFp8) MxFp8(values, scales, ref sink);
        else if (encoding == BlockEncoding.NvFp4) Fp4(values, scales, global, false, ref sink);
        else Fp4(values, scales, 1, true, ref sink);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Fp4<T>(ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales, float global, bool micro, ref T sink)
        where T : IGroups, allows ref struct
    {
        var table = Vector256.Create(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(HalfUnits))).AsByte();
        var pairs = MemoryMarshal.Cast<byte, Vector128<byte>>(values);
        for (int i = 0; i < pairs.Length; i++)
        {
            var weights = UnpackE2M1(pairs[i], table);
            float first, second;
            if (micro)
            {
                int code = scales[i];
                first = second = ExponentScale(code) * .5f;
                if (code >= 253 && Vector256.GreaterThanAny(Vector256.Abs(weights).AsByte(),
                        Vector256.Create((byte)(code == 254 ? 3 : 7))))
                    throw new InvalidDataException("Invalid E2M1 weight.");
            }
            else
            {
                first = HalfScale(scales[2 * i], global);
                second = HalfScale(scales[2 * i + 1], global);
            }
            AddGroup(weights.GetLower(), first, 32 * i, ref sink);
            AddGroup(weights.GetUpper(), second, 32 * i + 16, ref sink);
        }
        // NVFP4 tiles can contain an odd number of sixteen-element groups.
        if ((values.Length & 8) != 0)
        {
            var tail = Vector128.CreateScalar(MemoryMarshal.Read<ulong>(values[^8..])).AsByte();
            AddGroup(UnpackE2M1(tail, table).GetLower(), HalfScale(scales[^1], global), pairs.Length * 32, ref sink);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HalfScale(int code, float global)
    {
        if (code >= 127) throw new InvalidDataException("Invalid E4M3 scale.");
        return E4M3[code] * global * .5f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<sbyte> UnpackE2M1(Vector128<byte> packed, Vector256<byte> table)
    {
        // Each SafeTensors byte stores two adjacent weights. Expanding one byte per
        // word lets the same lane shuffle decode both groups without permuting them.
        var words = Avx2.ConvertToVector256Int16(packed);
        var indices = (words | Avx2.ShiftLeftLogical(words, 4)) & Vector256.Create((short)0x0F0F);
        return Avx2.Shuffle(table, indices.AsByte()).AsSByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddGroup<T>(Vector128<sbyte> signed, float half, int first, ref T sink)
        where T : IGroups, allows ref struct
    {
        if (Wide)
        {
            var decoded = Avx512F.ConvertToVector512Single(Avx512F.ConvertToVector512Int32(signed));
            sink.Add(first, decoded * half);
        }
        else
        {
            var low = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(signed));
            var high = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(
                Sse2.ShiftRightLogical128BitLane(signed, 8)));
            sink.Add(first, low * half, high * half);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MxFp8<T>(ReadOnlySpan<byte> values, ReadOnlySpan<byte> scales, ref T sink)
        where T : IGroups, allows ref struct
    {
        var codes = MemoryMarshal.Cast<byte, Vector128<byte>>(values);
        for (int i = 0; i < scales.Length; i++)
        {
            int scale = scales[i];
            float factor = ExponentScale(scale);
            for (int j = 2 * i; j < 2 * (i + 1); ++j)
            {
                var packed = codes[j];
                if (Vector128.EqualsAny(packed & Vector128.Create((byte)127), Vector128.Create((byte)127)))
                    throw new InvalidDataException("Invalid E4M3 weight.");
                // Only 448 * 2^120 and larger exponent groups can overflow FP32.
                if (Wide)
                {
                    var weights = Expand(Avx512F.ConvertToVector512Int32(packed).AsUInt32()) * factor;
                    if (scale >= 247 && !Vector512.LessThanOrEqualAll(Vector512.Abs(weights), Vector512.Create(float.MaxValue)))
                        throw new InvalidDataException("Invalid E4M3 weight.");
                    sink.Add(16 * j, weights);
                }
                else
                {
                    var low = Expand(Avx2.ConvertToVector256Int32(packed).AsUInt32()) * factor;
                    var high = Expand(Avx2.ConvertToVector256Int32(Sse2.ShiftRightLogical128BitLane(packed, 8)).AsUInt32()) * factor;
                    if (scale >= 247 && !Vector256.LessThanOrEqualAll(Vector256.Max(Vector256.Abs(low), Vector256.Abs(high)),
                        Vector256.Create(float.MaxValue))) throw new InvalidDataException("Invalid E4M3 weight.");
                    sink.Add(16 * j, low, high);
                }
            }
        }
    }

    // Shift the E4M3 magnitude into FP32 exponent/mantissa positions and rebias it.
    // The first eight codes are subnormals, with no implicit leading one.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Expand(Vector512<uint> code)
    {
        var bias = Vector512.Create(120u << 23);
        var magnitude = code & Vector512.Create(127u);
        var offset = Vector512.LessThan(magnitude, Vector512.Create(8u)) & Vector512.Create(121u << 23);
        var value = ((magnitude << 20) + (bias | offset)).AsSingle() - offset.AsSingle();
        return (value.AsUInt32() | ((code >> 7) << 31)).AsSingle();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Expand(Vector256<uint> code)
    {
        var bias = Vector256.Create(120u << 23);
        var magnitude = code & Vector256.Create(127u);
        var offset = Vector256.LessThan(magnitude, Vector256.Create(8u)) & Vector256.Create(121u << 23);
        var value = ((magnitude << 20) + (bias | offset)).AsSingle() - offset.AsSingle();
        return (value.AsUInt32() | ((code >> 7) << 31)).AsSingle();
    }
}
